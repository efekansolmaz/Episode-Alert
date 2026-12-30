import { spawnSync } from "node:child_process";
import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { describe, expect, it } from "vitest";

const REPO_ROOT = resolve(__dirname, "../../..");
const CADDYFILE_PATH = resolve(REPO_ROOT, "infrastructure/caddy/Caddyfile");
const CADDY_IMAGE = "caddy:2.10.0-alpine";

function readCaddyfile(): string {
  return readFileSync(CADDYFILE_PATH, "utf8");
}

function isDockerCaddyAvailable(): boolean {
  const probe = spawnSync("docker", ["image", "inspect", CADDY_IMAGE], { encoding: "utf8" });
  return probe.status === 0;
}

describe("C12-H1 — Caddy access & error log redaction", () => {
  it("configures global and site JSON log filters stripping query strings, Referer, and feed tokens", () => {
    const caddyfile = readCaddyfile();

    expect(caddyfile).toContain("log default {");
    expect(caddyfile).toContain("output stdout");
    expect(caddyfile).toContain("format filter {");
    expect(caddyfile).toContain("wrap json");
    expect(caddyfile).toContain("request>uri regexp");
    expect(caddyfile).toContain("request>orig_uri regexp");
    expect(caddyfile).toContain("request>headers>Referer delete");
    expect(caddyfile).toContain("resp_headers>Location regexp");
    expect(caddyfile).toContain(
      "@sensitive_paths path_regexp (?i)^/+(api/calendar/feed/|(reset-password|verify-email|unsubscribe)(/|$))",
    );
    expect(caddyfile).toContain("log_skip @sensitive_paths");
  });

  const runRuntimeCaddyTests = isDockerCaddyAvailable();

  it.skipIf(!runRuntimeCaddyTests)(
    "validates production Caddyfile formatting, syntax, and adapted filter configuration",
    () => {
      const caddyfile = readCaddyfile();

      const fmtResult = spawnSync(
        "docker",
        [
          "run",
          "--rm",
          "-i",
          "-e",
          "APP_DOMAIN=app.example.com",
          "-e",
          "ACME_EMAIL=ops@example.com",
          CADDY_IMAGE,
          "sh",
          "-c",
          "cat > /tmp/Caddyfile && caddy fmt --diff /tmp/Caddyfile && caddy validate --config /tmp/Caddyfile",
        ],
        { input: caddyfile, encoding: "utf8" },
      );

      expect(fmtResult.status, fmtResult.stderr).toBe(0);
      expect(fmtResult.stdout).toContain("Valid configuration");

      const adaptResult = spawnSync(
        "docker",
        [
          "run",
          "--rm",
          "-i",
          "-e",
          "APP_DOMAIN=app.example.com",
          "-e",
          "ACME_EMAIL=ops@example.com",
          CADDY_IMAGE,
          "sh",
          "-c",
          "cat > /tmp/Caddyfile && caddy adapt --config /tmp/Caddyfile",
        ],
        { input: caddyfile, encoding: "utf8" },
      );

      expect(adaptResult.status, adaptResult.stderr).toBe(0);
      const adapted = JSON.parse(adaptResult.stdout) as {
        logging: {
          logs: Record<
            string,
            {
              encoder: {
                format: string;
                wrap: { format: string };
                fields: Record<string, { filter: string }>;
              };
            }
          >;
        };
      };

      for (const loggerName of ["default", "log0"]) {
        const logger = adapted.logging.logs[loggerName];
        expect(logger.encoder.format).toBe("filter");
        expect(logger.encoder.wrap.format).toBe("json");
        expect(logger.encoder.fields["request>headers>Referer"]?.filter).toBe("delete");
        expect(logger.encoder.fields["request>uri"]?.filter).toBe("regexp");
        expect(logger.encoder.fields["request>orig_uri"]?.filter).toBe("regexp");
        expect(logger.encoder.fields["resp_headers>Location"]?.filter).toBe("regexp");
      }
    },
    30_000,
  );

  it.skipIf(!runRuntimeCaddyTests)(
    "redacts query strings, Referer tokens, and feed tokens in live Caddy access and error logs",
    () => {
      const caddyfile = readCaddyfile();
      const adaptResult = spawnSync(
        "docker",
        [
          "run",
          "--rm",
          "-i",
          "-e",
          "APP_DOMAIN=app.example.com",
          "-e",
          "ACME_EMAIL=ops@example.com",
          CADDY_IMAGE,
          "sh",
          "-c",
          "cat > /tmp/Caddyfile && caddy adapt --config /tmp/Caddyfile",
        ],
        { input: caddyfile, encoding: "utf8" },
      );
      expect(adaptResult.status, adaptResult.stderr).toBe(0);

      const adapted = JSON.parse(adaptResult.stdout) as {
        admin?: { disabled?: boolean };
        apps: {
          http: {
            servers: Record<string, unknown>;
          };
          tls?: unknown;
        };
      };

      // Exercise the exact adapted production logging & routing config against real HTTP requests
      // by binding on :18080 without TLS and routing api:8080/web:8080 to an in-container mock server
      // plus an unreachable port for 502 error-log coverage.
      adapted.admin = { disabled: true };
      delete adapted.apps.tls;

      const srv0 = adapted.apps.http.servers.srv0 as {
        listen: string[];
        automatic_https?: { disable: boolean };
        routes: Array<{
          handle: Array<{
            routes?: Array<Record<string, unknown>>;
          }>;
        }>;
      };
      srv0.listen = [":18080"];
      srv0.automatic_https = { disable: true };

      // Point reverse_proxy upstreams in the adapted config to local mock upstream :18081.
      const serializedWithMockUpstreams = JSON.stringify(adapted)
        .replaceAll('"dial":"api:8080"', '"dial":"127.0.0.1:18081"')
        .replaceAll('"dial":"web:8080"', '"dial":"127.0.0.1:18081"');

      const patchedConfig = JSON.parse(serializedWithMockUpstreams) as typeof adapted;
      const patchedSiteRoutes = (patchedConfig.apps.http.servers.srv0 as typeof srv0).routes[0].handle[0]
        .routes!;

      // Insert a single error-probe route right before /api/* to verify global error logs also redact secrets.
      patchedSiteRoutes.splice(3, 0, {
        group: "group3",
        match: [{ path: ["/api/error-probe"] }],
        handle: [
          {
            handler: "reverse_proxy",
            upstreams: [{ dial: "127.0.0.1:19999" }],
          },
        ],
      });

      // Local mock upstream simulating api:8080 & web:8080 (including a redirect response carrying a token in Location).
      patchedConfig.apps.http.servers.mock_upstream = {
        listen: ["127.0.0.1:18081"],
        automatic_https: { disable: true },
        routes: [
          {
            match: [{ path: ["/api/redirect-probe"] }],
            handle: [
              {
                handler: "static_response",
                status_code: 302,
                headers: {
                  Location: ["https://app.example.com/reset-password?email=u@e.com&token=SECRET_LOC_TOKEN"],
                },
              },
            ],
          },
          {
            handle: [
              {
                handler: "static_response",
                status_code: 200,
                body: "ok",
              },
            ],
          },
        ],
      };

      const containerScript = `
cat > /tmp/caddy.json
caddy run --config /tmp/caddy.json > /tmp/access.log 2> /tmp/err.log &
PID=$!
sleep 1
(printf "POST /api/auth/refresh?email=u@e.com&token=SECRET_QUERY_TOKEN HTTP/1.1\\r\\nHost: app.example.com\\r\\nReferer: https://app.example.com/reset-password?email=u@e.com&token=SECRET_REFERER_TOKEN\\r\\nUser-Agent: EpisodeAlert-CaddyTest/1.0\\r\\nConnection: close\\r\\n\\r\\n"; sleep 0.2) | nc 127.0.0.1 18080 > /dev/null
(printf "GET /reset-password?email=u@e.com&token=SECRET_RESET_TOKEN HTTP/1.1\\r\\nHost: app.example.com\\r\\nConnection: close\\r\\n\\r\\n"; sleep 0.2) | nc 127.0.0.1 18080 > /dev/null
(printf "GET /RESET-PASSWORD/?email=u@e.com&token=SECRET_RESET_UPPER HTTP/1.1\\r\\nHost: app.example.com\\r\\nConnection: close\\r\\n\\r\\n"; sleep 0.2) | nc 127.0.0.1 18080 > /dev/null
(printf "GET //reset-password?email=u@e.com&token=SECRET_DOUBLE_SLASH HTTP/1.1\\r\\nHost: app.example.com\\r\\nConnection: close\\r\\n\\r\\n"; sleep 0.2) | nc 127.0.0.1 18080 > /dev/null
(printf "GET /verify-email?userId=11111111-1111-1111-1111-111111111111&token=SECRET_VERIFY_TOKEN HTTP/1.1\\r\\nHost: app.example.com\\r\\nConnection: close\\r\\n\\r\\n"; sleep 0.2) | nc 127.0.0.1 18080 > /dev/null
(printf "GET /VERIFY-EMAIL/?userId=11111111-1111-1111-1111-111111111111&token=SECRET_VERIFY_UPPER HTTP/1.1\\r\\nHost: app.example.com\\r\\nConnection: close\\r\\n\\r\\n"; sleep 0.2) | nc 127.0.0.1 18080 > /dev/null
(printf "GET /unsubscribe?token=SECRET_UNSUB_TOKEN HTTP/1.1\\r\\nHost: app.example.com\\r\\nConnection: close\\r\\n\\r\\n"; sleep 0.2) | nc 127.0.0.1 18080 > /dev/null
(printf "GET //UNSUBSCRIBE/?token=SECRET_UNSUB_DOUBLE HTTP/1.1\\r\\nHost: app.example.com\\r\\nConnection: close\\r\\n\\r\\n"; sleep 0.2) | nc 127.0.0.1 18080 > /dev/null
(printf "GET /api/calendar/feed/SECRET_FEED_TOKEN?download=1 HTTP/1.1\\r\\nHost: app.example.com\\r\\nConnection: close\\r\\n\\r\\n"; sleep 0.2) | nc 127.0.0.1 18080 > /dev/null
(printf "GET /api/error-probe?q=SECRET_502_QUERY HTTP/1.1\\r\\nHost: app.example.com\\r\\nReferer: https://app.example.com/reset-password?token=SECRET_502_REF\\r\\nConnection: close\\r\\n\\r\\n"; sleep 0.2) | nc 127.0.0.1 18080 > /dev/null
(printf "GET /api/redirect-probe?q=SECRET_REDIR_Q HTTP/1.1\\r\\nHost: app.example.com\\r\\nReferer: https://app.example.com/reset-password?token=SECRET_REDIR_REF\\r\\nConnection: close\\r\\n\\r\\n"; sleep 0.2) | nc 127.0.0.1 18080 > /dev/null
(printf "GET /discover?tab=trending&page=2 HTTP/1.1\\r\\nHost: app.example.com\\r\\nUser-Agent: EpisodeAlert-CaddyTest/1.0\\r\\nConnection: close\\r\\n\\r\\n"; sleep 0.2) | nc 127.0.0.1 18080 > /dev/null
sleep 0.5
kill $PID 2>/dev/null || true
sleep 0.3
echo "===ACCESS==="
cat /tmp/access.log
echo "===ERROR==="
cat /tmp/err.log
`;

      const runResult = spawnSync("docker", ["run", "--rm", "-i", CADDY_IMAGE, "sh", "-c", containerScript], {
        input: JSON.stringify(patchedConfig),
        encoding: "utf8",
      });

      expect(runResult.status, runResult.stderr).toBe(0);
      const output = runResult.stdout;
      const accessSection = output.split("===ACCESS===")[1]?.split("===ERROR===")[0] ?? "";
      const errorSection = output.split("===ERROR===")[1] ?? "";

      const secrets = [
        "SECRET_QUERY_TOKEN",
        "SECRET_REFERER_TOKEN",
        "SECRET_RESET_TOKEN",
        "SECRET_RESET_UPPER",
        "SECRET_DOUBLE_SLASH",
        "SECRET_VERIFY_TOKEN",
        "SECRET_VERIFY_UPPER",
        "SECRET_UNSUB_TOKEN",
        "SECRET_UNSUB_DOUBLE",
        "SECRET_FEED_TOKEN",
        "SECRET_502_QUERY",
        "SECRET_502_REF",
        "SECRET_REDIR_Q",
        "SECRET_REDIR_REF",
        "SECRET_LOC_TOKEN",
      ];
      for (const secret of secrets) {
        expect(accessSection, `${secret} leaked into Caddy stdout access log`).not.toContain(secret);
        expect(errorSection, `${secret} leaked into Caddy stderr error log`).not.toContain(secret);
      }

      const accessEntries = accessSection
        .trim()
        .split(/\r?\n/)
        .filter(Boolean)
        .map((line) => JSON.parse(line)) as Array<{
        status: number;
        duration: number;
        request: {
          method: string;
          uri: string;
          host: string;
          headers: Record<string, string[]>;
        };
        resp_headers?: Record<string, string[]>;
      }>;

      const refreshEntry = accessEntries.find(
        (e) => e.request.method === "POST" && e.request.uri === "/api/auth/refresh",
      );
      expect(refreshEntry).toBeDefined();
      expect(refreshEntry?.status).toBe(200);
      expect(refreshEntry?.request.headers.Referer).toBeUndefined();
      expect(refreshEntry?.request.headers["User-Agent"]).toEqual(["EpisodeAlert-CaddyTest/1.0"]);
      expect(refreshEntry?.duration).toBeTypeOf("number");

      const discoverEntry = accessEntries.find(
        (e) => e.request.method === "GET" && e.request.uri === "/discover",
      );
      expect(discoverEntry).toBeDefined();
      expect(discoverEntry?.status).toBe(200);

      const redirEntry = accessEntries.find((e) => e.request.uri === "/api/redirect-probe");
      expect(redirEntry).toBeDefined();
      expect(redirEntry?.status).toBe(302);
      expect(redirEntry?.resp_headers?.Location).toEqual(["https://app.example.com/reset-password"]);

      const errorAccessEntry = accessEntries.find((e) => e.request.uri === "/api/error-probe");
      expect(errorAccessEntry).toBeDefined();
      expect(errorAccessEntry?.status).toBe(502);
      expect(errorAccessEntry?.request.headers.Referer).toBeUndefined();

      // Sensitive paths (/reset-password, /verify-email, /unsubscribe, and /api/calendar/feed/) must be skipped from stdout access logs.
      expect(accessEntries.some((e) => e.request.uri.toLowerCase().includes("reset-password"))).toBe(false);
      expect(accessEntries.some((e) => e.request.uri.toLowerCase().includes("verify-email"))).toBe(false);
      expect(accessEntries.some((e) => e.request.uri.toLowerCase().includes("unsubscribe"))).toBe(false);
      expect(accessEntries.some((e) => e.request.uri.toLowerCase().includes("/api/calendar/feed/"))).toBe(
        false,
      );

      // Verify stderr error log still recorded the 502 diagnostic while redacting query & Referer.
      const errorEntries = errorSection
        .trim()
        .split(/\r?\n/)
        .filter(Boolean)
        .map((line) => JSON.parse(line)) as Array<{
        logger?: string;
        status?: number;
        request?: { uri?: string; headers?: Record<string, string[]> };
      }>;
      const proxyErrorEntry = errorEntries.find((e) => e.logger === "http.log.error.log0");
      expect(proxyErrorEntry).toBeDefined();
      expect(proxyErrorEntry?.status).toBe(502);
      expect(proxyErrorEntry?.request?.uri).toBe("/api/error-probe");
      expect(proxyErrorEntry?.request?.headers?.Referer).toBeUndefined();
    },
    30_000,
  );
});

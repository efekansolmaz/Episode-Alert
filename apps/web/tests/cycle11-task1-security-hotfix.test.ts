import { readFileSync } from "node:fs";
import { resolve } from "node:path";
import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";

const WEB_ROOT = resolve(__dirname, "..");

function readWebFile(relativePath: string): string {
  return readFileSync(resolve(WEB_ROOT, relativePath), "utf8");
}

function extractNginxLocationBlock(conf: string, headerStart: string): string {
  const idx = conf.indexOf(headerStart);
  if (idx === -1) {
    throw new Error(`Nginx location block not found: ${headerStart}`);
  }
  const openBrace = conf.indexOf("{", idx);
  let depth = 0;
  for (let i = openBrace; i < conf.length; i++) {
    if (conf[i] === "{") depth++;
    else if (conf[i] === "}") {
      depth--;
      if (depth === 0) {
        return conf.slice(idx, i + 1);
      }
    }
  }
  throw new Error(`Unclosed Nginx location block: ${headerStart}`);
}

describe("Cycle 11 Task 1 — Nginx log redaction & CSP script-src hardening", () => {
  it("prevents /reset-password internal redirect and sanitizes query/feed tokens in nginx access logs", () => {
    const nginxConf = readWebFile("nginx.conf");

    expect(nginxConf).toContain("map $request_uri $ea_log_uri");
    expect(nginxConf).toContain("map $http_referer $ea_log_referer");
    expect(nginxConf).toContain("log_format episodealert_safe");
    expect(nginxConf).toContain("access_log /var/log/nginx/access.log episodealert_safe;");
    expect(nginxConf).not.toMatch(/log_format\s+episodealert_safe[\s\S]*?"\$request"/);

    const resetBlock = extractNginxLocationBlock(
      nginxConf,
      "location ~* ^/(reset-password|verify-email|unsubscribe)(/|$)",
    );
    expect(resetBlock).toContain("access_log off;");
    expect(resetBlock).toContain('add_header Cache-Control "no-store" always;');
    expect(resetBlock).toContain('add_header Referrer-Policy "no-referrer" always;');
    expect(resetBlock).toContain("try_files /index.html =404;");
    expect(resetBlock).not.toContain("try_files $uri $uri/ /index.html;");
  });

  it("removes 'unsafe-inline' from all script-src directives in nginx.conf and inline <script> from index.html", () => {
    const nginxConf = readWebFile("nginx.conf");
    const scriptSrcMatches = nginxConf.match(/script-src[^;"]+/g) ?? [];
    expect(scriptSrcMatches.length).toBeGreaterThanOrEqual(5);
    for (const directive of scriptSrcMatches) {
      expect(directive).not.toContain("'unsafe-inline'");
      expect(directive).toBe("script-src 'self'");
    }

    const indexHtml = readWebFile("index.html");
    expect(indexHtml).toContain('<script src="/theme-init.js"></script>');
    const scriptTags = [...indexHtml.matchAll(/<script\b([^>]*)>([\s\S]*?)<\/script>/gi)];
    expect(scriptTags.length).toBeGreaterThanOrEqual(2);
    for (const [, attrs, body] of scriptTags) {
      expect(attrs).toMatch(/\bsrc=/i);
      expect(body.trim()).toBe("");
    }
  });
});

describe("Cycle 11 Task 1 — external theme-init.js runtime behavior", () => {
  const scriptSource = readWebFile("public/theme-init.js");

  beforeEach(() => {
    document.documentElement.className = "dark";
    document.documentElement.lang = "en";
    document.head.innerHTML = '<meta name="theme-color" content="#0B0D12" />';
    localStorage.clear();
  });

  afterEach(() => {
    vi.restoreAllMocks();
    localStorage.clear();
  });

  function runThemeInit(): void {
    // Execute the exact static initialization script in the jsdom window context.
    new Function(scriptSource)();
  }

  it("applies light theme, meta theme-color, and stored language", () => {
    localStorage.setItem("ea_theme", "light");
    localStorage.setItem("ea_lang", "tr");

    runThemeInit();

    expect(document.documentElement.classList.contains("light")).toBe(true);
    expect(document.documentElement.classList.contains("dark")).toBe(false);
    expect(document.querySelector('meta[name="theme-color"]')?.getAttribute("content")).toBe("#F8FAFC");
    expect(document.documentElement.lang).toBe("tr");
  });

  it("resolves system theme preference via matchMedia and handles storage errors gracefully", () => {
    localStorage.setItem("ea_theme", "system");
    Object.defineProperty(window, "matchMedia", {
      configurable: true,
      value: vi.fn().mockReturnValue({ matches: false }),
    });

    runThemeInit();

    expect(document.documentElement.classList.contains("light")).toBe(true);
    expect(document.querySelector('meta[name="theme-color"]')?.getAttribute("content")).toBe("#F8FAFC");

    vi.spyOn(Storage.prototype, "getItem").mockImplementation(() => {
      throw new Error("SecurityError");
    });
    expect(() => runThemeInit()).not.toThrow();
  });
});

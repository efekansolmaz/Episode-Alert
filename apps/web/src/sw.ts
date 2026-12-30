/// <reference lib="webworker" />
import { clientsClaim } from "workbox-core";
import { cleanupOutdatedCaches, createHandlerBoundToURL, precacheAndRoute } from "workbox-precaching";
import { NavigationRoute, registerRoute } from "workbox-routing";
import { resolveSafeNotificationUrl } from "./lib/swUrl";

declare let self: ServiceWorkerGlobalScope & {
  __WB_MANIFEST: Array<{ url: string; revision: string | null }>;
};

self.skipWaiting();
clientsClaim();
cleanupOutdatedCaches();
precacheAndRoute(self.__WB_MANIFEST || []);

const NAVIGATION_ROUTE_DENYLIST: RegExp[] = [
  /^\/api\//,
  /^\/health\//,
  /^\/swagger/,
  /^\/+reset-password(?:\/|\?|$)/i,
  /^\/+verify-email(?:\/|\?|$)/i,
  /^\/+unsubscribe(?:\/|\?|$)/i,
];

try {
  const handler = createHandlerBoundToURL("/index.html");
  registerRoute(new NavigationRoute(handler, { denylist: NAVIGATION_ROUTE_DENYLIST }));
} catch {
  // Dev or test mode where index.html is not precached.
}

interface PushPayload {
  title?: string;
  body?: string;
  url?: string;
  tag?: string;
}

self.addEventListener("push", (event) => {
  let data: PushPayload;
  try {
    data = event.data ? (event.data.json() as PushPayload) : {};
  } catch {
    data = { title: "EpisodeAlert", body: event.data?.text() ?? "" };
  }
  const title = data.title || "EpisodeAlert";
  const safeUrl = resolveSafeNotificationUrl(data.url || "/notifications", self.location.origin);
  const options: NotificationOptions = {
    body: data.body || "",
    icon: "/icons/icon-192.png",
    badge: "/icons/badge-96.png",
    tag: data.tag || "episodealert",
    data: { url: safeUrl },
  };
  event.waitUntil(self.registration.showNotification(title, options));
});

self.addEventListener("notificationclick", (event) => {
  event.notification.close();
  const rawUrl = (event.notification.data as { url?: unknown } | undefined)?.url || "/notifications";
  const targetUrl = resolveSafeNotificationUrl(rawUrl, self.location.origin);
  event.waitUntil(
    (async () => {
      const windowClients = await self.clients.matchAll({ type: "window", includeUncontrolled: true });
      for (const client of windowClients) {
        if ("focus" in client) {
          await client.focus();
          if ("navigate" in client) {
            await client.navigate(targetUrl);
          }
          return client;
        }
      }
      return self.clients.openWindow(targetUrl);
    })(),
  );
});

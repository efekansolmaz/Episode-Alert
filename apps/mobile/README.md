# EpisodeAlert Mobile (Future Phase — React Native & Expo)

This directory is reserved for the future native iOS and Android application built with **React Native** and **Expo**.

## Planned Architecture & Shared Packages

The monorepo is structured so the mobile app can directly consume the existing workspace packages without duplicating API contracts or business rules:

* `@episodealert/shared-types` (`packages/shared-types`): All TypeScript DTOs, enum unions, and request/response contracts.
* `@episodealert/api-client` (`packages/api-client`): Typed REST client talking to `EpisodeAlert.API`.
* **Push Notifications**: The backend's `INotificationChannel` abstraction and `notification_devices` table (`DeviceType`) are designed so an `ExpoPushNotificationChannel` / FCM / APNs implementation can be registered alongside `InAppNotificationChannel` and `WebPushNotificationChannel` without changing core reminder scheduling or transactional outbox logic.
* **Localization**: Translation JSON namespaces in `apps/web/src/locales/{en,tr}` can be shared or lifted into a workspace package when native development begins.

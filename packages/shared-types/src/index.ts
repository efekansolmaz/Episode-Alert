/**
 * EpisodeAlert REST API contract types.
 * Source of truth: docs/API.md. Property names are camelCase, enum values snake_case,
 * instants are ISO-8601 UTC strings, dates are `YYYY-MM-DD`, times of day `HH:mm`.
 */

// ---------------------------------------------------------------------------
// Enums
// ---------------------------------------------------------------------------

export type ShowType = "tv" | "anime";
export type ReleaseStatus = "scheduled" | "aired_confirmed" | "delayed" | "unknown";
export type Confidence = "low" | "medium" | "high";
export type Provider = "tvmaze" | "tmdb" | "anilist" | "imdb" | "thetvdb" | "mal" | "dev_seed";
export type TrackingStatus = "watching" | "plan_to_watch" | "completed" | "paused" | "dropped";
export type AvailabilityType = "flatrate" | "free" | "ads" | "rent" | "buy";
export type NotificationChannel = "in_app" | "web_push" | "email";
export type NotificationType = "upcoming_reminder" | "aired" | "release_changed" | "test";
export type SmtpConfigurationStatus = "not_configured" | "invalid_configuration" | "configured";
export type Language = "en" | "tr";
export type ThemePreference = "dark" | "light" | "system";
export type ShowStatus = "running" | "ended" | "upcoming" | "in_production" | "canceled" | "unknown";
export type ProviderStatus = "ok" | "unavailable" | "not_configured";
export type ScheduledNotificationStatus =
  "pending" | "enqueued" | "sent" | "cancelled" | "skipped" | "failed";
export type DeliveryStatus = "delivered" | "failed" | "expired_subscription";
export type AvailabilityStatus = "ok" | "no_data" | "not_configured";
export type ErrorCode =
  | "validation_failed"
  | "unauthorized"
  | "forbidden"
  | "not_found"
  | "conflict"
  | "rate_limited"
  | "provider_unavailable"
  | "invalid_credentials"
  | "invalid_refresh_token"
  | "email_taken"
  | "invalid_token"
  | "email_not_verified"
  | "email_unsubscribed"
  | "email_delivery_suppressed"
  | "email_unavailable"
  | "duplicate_rule"
  | "rule_limit_reached"
  | "device_limit_reached"
  | "internal_error";

export const SHOW_TYPES: readonly ShowType[] = ["tv", "anime"];
export const RELEASE_STATUSES: readonly ReleaseStatus[] = [
  "scheduled",
  "aired_confirmed",
  "delayed",
  "unknown",
];
export const TRACKING_STATUSES: readonly TrackingStatus[] = [
  "watching",
  "plan_to_watch",
  "completed",
  "paused",
  "dropped",
];
export const NOTIFICATION_CHANNELS: readonly NotificationChannel[] = ["in_app", "web_push", "email"];
export const NOTIFICATION_TYPES: readonly NotificationType[] = [
  "upcoming_reminder",
  "aired",
  "release_changed",
  "test",
];

/** Reserved internal country code meaning "worldwide". */
export const WORLDWIDE = "WW";

// ---------------------------------------------------------------------------
// Common
// ---------------------------------------------------------------------------

export interface Paged<T> {
  items: T[];
  page: number;
  pageSize: number;
  totalCount: number;
  totalPages: number;
}

export interface PageQuery {
  page?: number;
  pageSize?: number;
}

/** RFC 7807 Problem Details as returned by the API. */
export interface ProblemDetails {
  type?: string;
  title?: string;
  status?: number;
  detail?: string;
  code?: ErrorCode | string;
  traceId?: string;
  errors?: Record<string, string[]>;
}

// ---------------------------------------------------------------------------
// Users & auth
// ---------------------------------------------------------------------------

export interface UserDto {
  id: string;
  email: string;
  displayName: string;
  createdAt: string;
}

export interface AuthResponse {
  accessToken: string;
  expiresAt: string;
  user: UserDto;
}

export interface PreferencesDto {
  language: Language;
  timeZone: string;
  defaultCountryCode: string;
  theme: ThemePreference;
  quietHoursEnabled: boolean;
  quietHoursStart: string;
  quietHoursEnd: string;
}

export interface UserRegionDto {
  countryCode: string;
  isPrimary: boolean;
}

export interface UserProfileDto extends UserDto {
  preferences: PreferencesDto;
  regions: UserRegionDto[];
}

export interface RegisterRequest {
  email: string;
  password: string;
  displayName: string;
  language?: Language;
  timeZone?: string;
  countryCode?: string;
}

export interface LoginRequest {
  email: string;
  password: string;
}

export interface ForgotPasswordRequest {
  email: string;
}

export interface ResetPasswordRequest {
  email: string;
  token: string;
  newPassword: string;
}

export interface VerifyEmailRequest {
  userId: string;
  token: string;
}

export interface ChangePasswordRequest {
  currentPassword: string;
  newPassword: string;
}

export interface DeleteAccountRequest {
  currentPassword: string;
}

export interface SessionDto {
  familyId: string;
  createdAt: string;
  expiresAt: string;
  createdByIp: string | null;
  userAgent: string | null;
  isCurrent: boolean;
}

export interface UpdateProfileRequest {
  displayName: string;
}

export interface UpdateRegionsRequest {
  primary: string;
  additional: string[];
}

export interface RegionDto {
  code: string;
  name: string;
}

// ---------------------------------------------------------------------------
// Shows
// ---------------------------------------------------------------------------

export interface ShowSummaryDto {
  id: string | null;
  sourceKey: string;
  title: string;
  originalTitle: string | null;
  overview: string | null;
  posterUrl: string | null;
  backdropUrl: string | null;
  showType: ShowType;
  status: ShowStatus | string | null;
  firstAirDate: string | null;
  year: number | null;
  genres: string[];
  originCountry: string | null;
  isFollowed: boolean;
  isDemo: boolean;
  sources: Provider[];
}

export interface PlatformDto {
  id: string;
  name: string;
  logoUrl: string | null;
  websiteUrl: string | null;
  tmdbProviderId?: number | null;
}

export interface ReleaseDto {
  id: string;
  countryCode: string;
  scheduledAtUtc: string;
  isTimeKnown: boolean;
  status: ReleaseStatus;
  confidence: Confidence;
  source: Provider;
  network: string | null;
  platform: PlatformDto | null;
  lastVerifiedAt: string | null;
}

export interface CalendarItemDto {
  releaseId: string;
  episodeId: string;
  showId: string;
  showTitle: string;
  showType: ShowType;
  posterUrl: string | null;
  seasonNumber: number;
  episodeNumber: number;
  episodeName: string | null;
  scheduledAtUtc: string;
  isTimeKnown: boolean;
  countryCode: string;
  isRegionalMatch: boolean;
  status: ReleaseStatus;
  confidence: Confidence;
  source: Provider;
  network: string | null;
  platform: PlatformDto | null;
  isFollowed: boolean;
  isWatched: boolean;
  lastVerifiedAt: string | null;
  isDemo: boolean;
}

/** `GET /api/shows/{id}/releases` returns `ReleaseItem[]` which are `CalendarItemDto`s. */
export type ReleaseItem = CalendarItemDto;

export interface ProviderStatusDto {
  provider: Provider;
  status: ProviderStatus;
  message: string | null;
}

export interface ShowSearchResponse {
  items: ShowSummaryDto[];
  providers: ProviderStatusDto[];
}

export interface PopularShowsResponse {
  items: ShowSummaryDto[];
  providers: ProviderStatusDto[];
  source: Provider | "catalog";
}

export interface GenreDto {
  id: string;
  name: string;
}

export interface ImportShowRequest {
  sourceKey: string;
}

export interface ImportShowResponse {
  id: string;
}

export interface SeasonDto {
  id: string;
  seasonNumber: number;
  name: string | null;
  overview: string | null;
  airDate: string | null;
  episodeCount: number;
  watchedCount: number;
}

export interface EpisodeDto {
  id: string;
  seasonNumber: number;
  episodeNumber: number;
  name: string | null;
  overview: string | null;
  runtime: number | null;
  airDate: string | null;
  isWatched: boolean;
  releases: ReleaseDto[];
}

export interface ExternalIdDto {
  provider: Provider;
  externalId: string;
  url: string | null;
}

export interface ShowTrackingDto {
  isFavorite: boolean;
  trackingStatus: TrackingStatus;
  addedAt: string;
  watchedCount: number;
  totalEpisodes: number;
  notificationsMuted?: boolean;
}

export interface ShowDetailDto extends ShowSummaryDto {
  id: string;
  endDate: string | null;
  originalLanguage: string | null;
  network: string | null;
  seasons: SeasonDto[];
  externalIds: ExternalIdDto[];
  tracking: ShowTrackingDto | null;
  nextRelease: CalendarItemDto | null;
  lastSyncedAt: string | null;
  attribution: string[];
}

export interface PlatformAvailabilityDto {
  platform: PlatformDto;
  availabilityType: AvailabilityType;
  lastCheckedAt: string;
}

export interface AvailabilityResponse {
  showId: string;
  countryCode: string;
  status: AvailabilityStatus;
  platforms: PlatformAvailabilityDto[];
  attribution: string | null;
}

export type RecommendationRelationType = "similar" | "sequel" | "prequel" | "side_story" | "spin_off";

export interface ShowRecommendationItemDto extends ShowSummaryDto {
  relationType: RecommendationRelationType;
}

export interface ShowRecommendationsResponse {
  showId: string;
  items: ShowRecommendationItemDto[];
  providers: ProviderStatusDto[];
}

export type PersonalizedRecommendationMode = "personalized" | "empty_watchlist" | "fallback_catalog";

export type PersonalizedRecommendationReasonType =
  "because_you_follow" | "related_to_followed" | "genre_match" | "catalog_popular";

export interface PersonalizedRecommendationReasonDto {
  type: PersonalizedRecommendationReasonType;
  sourceShowId: string | null;
  sourceShowTitle: string | null;
  relationType: RecommendationRelationType | null;
  genre: string | null;
}

export interface PersonalizedRecommendationItemDto extends ShowSummaryDto {
  reason: PersonalizedRecommendationReasonDto;
}

export interface PersonalizedRecommendationsResponse {
  mode: PersonalizedRecommendationMode;
  items: PersonalizedRecommendationItemDto[];
  providers: ProviderStatusDto[];
}

export interface PersonalizedRecommendationsQuery {
  limit?: number;
}

export interface SearchShowsQuery {
  q: string;
  type?: "all" | ShowType;
}

export interface PopularShowsQuery {
  type: ShowType;
  sort?: "popular" | "trending";
  genre?: string;
  country?: string;
  page?: number;
  watchRegion?: string;
  platforms?: readonly string[];
  availability?: readonly AvailabilityType[];
}

// ---------------------------------------------------------------------------
// Watchlist & progress
// ---------------------------------------------------------------------------

export type WatchlistSort = "title" | "next_episode" | "added_desc";

export interface NextUnwatchedEpisodeDto {
  episodeId: string;
  seasonNumber: number;
  episodeNumber: number;
  episodeName: string | null;
  airDate: string | null;
  scheduledAtUtc: string | null;
  isTimeKnown: boolean;
  countryCode: string | null;
  releaseStatus: ReleaseStatus | null;
}

export interface UserShowDto {
  show: ShowSummaryDto;
  addedAt: string;
  isFavorite: boolean;
  trackingStatus: TrackingStatus;
  nextRelease: CalendarItemDto | null;
  watchedCount: number;
  totalEpisodes: number;
  notificationsMuted?: boolean;
  airedUnwatchedCount?: number;
  nextUnwatchedEpisode?: NextUnwatchedEpisodeDto | null;
}

export interface WatchlistQuery extends PageQuery {
  q?: string;
  type?: ShowType;
  favorite?: boolean;
  status?: TrackingStatus;
  muted?: boolean;
  sort?: WatchlistSort;
  platformId?: string;
  country?: string;
  myServices?: boolean;
  unwatchedOnly?: boolean;
}

export interface UpdateUserShowRequest {
  isFavorite?: boolean;
  trackingStatus?: TrackingStatus;
  notificationsMuted?: boolean;
}

export interface EpisodeProgressDto {
  episodeId: string;
  showId: string;
  watchedAt: string;
  previousTrackingStatus?: TrackingStatus | null;
  currentTrackingStatus?: TrackingStatus | null;
  trackingStatusChanged?: boolean;
}

export interface SeasonProgressDto {
  showId: string;
  seasonNumber: number;
  affectedCount: number;
  watchedCount: number;
  totalCount: number;
  previousTrackingStatus?: TrackingStatus | null;
  currentTrackingStatus?: TrackingStatus | null;
  trackingStatusChanged?: boolean;
}

export interface MarkWatchedUpToRequest {
  episodeId: string;
  watchedAt?: string;
}

export interface ShowProgressUpToDto {
  showId: string;
  upToEpisodeId: string;
  seasonNumber: number;
  episodeNumber: number;
  affectedCount: number;
  watchedCount: number;
  totalCount: number;
  previousTrackingStatus?: TrackingStatus | null;
  currentTrackingStatus?: TrackingStatus | null;
  trackingStatusChanged?: boolean;
}

export interface UpNextItemDto {
  showId: string;
  showTitle: string;
  showType: ShowType;
  posterUrl: string | null;
  episodeId: string;
  seasonNumber: number;
  episodeNumber: number;
  episodeName: string | null;
  airDate: string | null;
  scheduledAtUtc: string | null;
  isTimeKnown: boolean;
  countryCode: string | null;
  releaseStatus: ReleaseStatus | null;
  remainingAiredUnwatchedCount: number;
  lastWatchedAt: string | null;
}

export interface MarkWatchedRequest {
  watchedAt?: string;
}

// ---------------------------------------------------------------------------
// Calendar
// ---------------------------------------------------------------------------

export interface CalendarQuery {
  country?: string;
  from?: string;
  to?: string;
  timeZone?: string;
  showType?: ShowType;
  platform?: string;
  status?: ReleaseStatus;
  followedOnly?: boolean;
  includeOriginal?: boolean;
  myServices?: boolean;
}

export interface MissedCalendarQuery {
  days?: number;
  limit?: number;
}

export interface CalendarResponse {
  country: string;
  timeZone: string;
  from: string;
  to: string;
  items: CalendarItemDto[];
}

export interface CalendarFeedStatusDto {
  hasActiveFeed: boolean;
  createdAt: string | null;
  lastAccessedAt: string | null;
}

export interface CalendarFeedRotatedDto {
  feedPath: string;
  createdAt: string;
}

// ---------------------------------------------------------------------------
// User statistics & data export
// ---------------------------------------------------------------------------

export interface UserShowStatusCountsDto {
  watching: number;
  planToWatch: number;
  completed: number;
  paused: number;
  dropped: number;
}

export interface UserShowTypeCountsDto {
  tv: number;
  anime: number;
}

export interface RecentlyWatchedEpisodeDto {
  episodeId: string;
  showId: string;
  showTitle: string;
  showType: ShowType;
  posterUrl: string | null;
  seasonNumber: number;
  episodeNumber: number;
  episodeTitle: string | null;
  runtime: number | null;
  watchedAt: string;
}

export interface UserStatsDto {
  totalShows: number;
  favoriteShows: number;
  mutedShows: number;
  byStatus: UserShowStatusCountsDto;
  byType: UserShowTypeCountsDto;
  totalWatchedEpisodes: number;
  totalTrackedEpisodes: number;
  watchedTrackedEpisodes: number;
  watchedEpisodesWithRuntime: number;
  watchedEpisodesWithoutRuntime: number;
  estimatedWatchTimeMinutes: number | null;
  upcomingNext7Days: number;
  upcomingNext30Days: number;
  recentlyWatched: RecentlyWatchedEpisodeDto[];
}

export interface ExportShowItemDto {
  showId: string;
  title: string;
  originalTitle: string | null;
  showType: ShowType;
  status: string | null;
  firstAirDate: string | null;
  trackingStatus: TrackingStatus;
  isFavorite: boolean;
  notificationsMuted: boolean;
  addedAt: string;
  externalIds: ExternalIdDto[];
}

export interface ExportWatchedEpisodeDto {
  episodeId: string;
  showId: string;
  showTitle: string;
  seasonNumber: number;
  episodeNumber: number;
  episodeTitle: string | null;
  runtime: number | null;
  watchedAt: string;
}

export interface ExportReminderRuleDto {
  offsetMinutes: number;
  notificationChannel: NotificationChannel;
  isEnabled: boolean;
}

export interface UserExportDto {
  schemaVersion: number;
  exportedAtUtc: string;
  preferences: PreferencesDto;
  regions: UserRegionDto[];
  watchlist: ExportShowItemDto[];
  watchedEpisodes: ExportWatchedEpisodeDto[];
  reminderRules: ExportReminderRuleDto[];
}

export interface ImportShowItemDto {
  showId?: string | null;
  title?: string | null;
  trackingStatus: TrackingStatus;
  isFavorite: boolean;
  notificationsMuted: boolean;
  addedAt?: string | null;
  externalIds?: ExternalIdDto[] | null;
}

export interface ImportWatchedEpisodeDto {
  episodeId?: string | null;
  showId?: string | null;
  seasonNumber: number;
  episodeNumber: number;
  watchedAt?: string | null;
}

export interface UserImportRequest {
  schemaVersion: number;
  watchlist: ImportShowItemDto[];
  watchedEpisodes: ImportWatchedEpisodeDto[];
}

export interface ImportSkippedShowDto {
  title: string;
  reason: string;
}

export interface UserImportResultDto {
  dryRun: boolean;
  watchlistAdded: number;
  watchlistUpdated: number;
  watchlistUnchanged: number;
  watchlistSkipped: number;
  episodesImported: number;
  episodesAlreadyWatched: number;
  episodesSkipped: number;
  unmatchedShows: ImportSkippedShowDto[];
}

// ---------------------------------------------------------------------------
// Platforms
// ---------------------------------------------------------------------------

export interface DiscoverPlatformDto {
  key: string;
  id: string | null;
  tmdbProviderId: number | null;
  name: string;
  logoUrl: string | null;
  websiteUrl: string | null;
  displayPriority: number;
}

export interface DiscoverPlatformsResponse {
  countryCode: string;
  source: "tmdb" | "catalog";
  items: DiscoverPlatformDto[];
  providers: ProviderStatusDto[];
}

export interface ShowPlatformsDto {
  showId: string;
  platforms: { platform: PlatformDto; availabilityType: AvailabilityType; lastCheckedAt?: string }[];
}

export const MAX_USER_STREAMING_SERVICES = 30;

export interface UserStreamingServiceDto {
  platformKey: string;
  streamingPlatformId: string | null;
  tmdbProviderId: number | null;
  displayName: string;
  logoPath: string | null;
  websiteUrl: string | null;
  createdAt: string;
}

export interface UserStreamingServicesResponse {
  items: UserStreamingServiceDto[];
}

export interface UpdateUserStreamingServicesRequest {
  platformKeys: string[];
  countryCode?: string | null;
}

// ---------------------------------------------------------------------------
// Notifications
// ---------------------------------------------------------------------------

export interface NotificationPreferencesDto {
  enabled: boolean;
  channels: NotificationChannel[];
  airedNotificationsEnabled: boolean;
  releaseChangeNotificationsEnabled: boolean;
  quietHoursEnabled: boolean;
  quietHoursStart: string;
  quietHoursEnd: string;
}

export interface ReminderRuleDto {
  id: string;
  offsetMinutes: number;
  isEnabled: boolean;
  channel: NotificationChannel;
  createdAt: string;
}

export interface ReminderRuleRequest {
  offsetMinutes: number;
  isEnabled: boolean;
  channel: NotificationChannel;
}

export interface DeviceDto {
  id: string;
  deviceType: "web_push";
  isActive: boolean;
  createdAt: string;
  lastUsedAt: string | null;
  userAgent: string | null;
}

export interface RegisterDeviceRequest {
  deviceType: "web_push";
  endpoint: string;
  keys: { p256dh: string; auth: string };
  userAgent?: string;
}

export interface PushConfigDto {
  enabled: boolean;
  publicKey: string | null;
}

export interface EmailConfigDto {
  enabled: boolean;
  configured: boolean;
  configurationStatus: SmtpConfigurationStatus;
  canDeliver: boolean;
  availabilityReason: string | null;
  cooldownUntil: string | null;
  requireVerifiedEmail: boolean;
  emailConfirmed: boolean;
  unsubscribedAt: string | null;
  deliverySuppressedAt: string | null;
  deliverySuppressionReason: string | null;
  failureCount: number;
  lastDeliveredAt: string | null;
  configFingerprint?: string | null;
  configSource?: string | null;
  effectiveSecurityMode?: string | null;
  credentialMode?: string | null;
  invalidSettingKey?: string | null;
}

export interface EmailVerificationSendResponseDto {
  status: "sent" | "already_verified" | string;
}

export interface UnsubscribeEmailRequest {
  token: string;
}

export interface EmailUnsubscribeResultDto {
  unsubscribed: boolean;
  alreadyUnsubscribed: boolean;
}

export interface ScheduledNotificationDto {
  id: string;
  type: NotificationType;
  channel: NotificationChannel;
  dueAtUtc: string;
  status: ScheduledNotificationStatus;
  showId: string;
  showTitle: string;
  seasonNumber: number;
  episodeNumber: number;
  episodeName: string | null;
  releaseAtUtc: string;
  countryCode: string;
  offsetMinutes: number | null;
}

export interface NotificationHistoryDto {
  id: string;
  type: NotificationType;
  channel: NotificationChannel;
  title: string;
  body: string;
  url: string | null;
  showId: string | null;
  episodeReleaseId: string | null;
  sentAt: string;
  deliveryStatus: DeliveryStatus;
  readAt: string | null;
}

export interface NotificationHistoryQuery extends PageQuery {
  type?: NotificationType;
  channel?: NotificationChannel;
  unreadOnly?: boolean;
}

export interface UnreadCountDto {
  count: number;
}

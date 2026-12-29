namespace EpisodeAlert.Domain.Enums;

// NOTE: enum member names are chosen so that their snake_case form is the public API/database value
// (e.g. Tvmaze -> "tvmaze", AiredConfirmed -> "aired_confirmed").

public enum ShowType { Tv, Anime }

public enum ReleaseStatus { Scheduled, AiredConfirmed, Delayed, Unknown }

public enum Confidence { Low, Medium, High }

public enum ProviderKind { Tvmaze, Tmdb, Anilist, Imdb, Thetvdb, Mal, DevSeed }

public enum DataOrigin { Provider, DevSeed }

public enum TrackingStatus { Watching, PlanToWatch, Completed, Paused, Dropped }

public enum AvailabilityType { Flatrate, Free, Ads, Rent, Buy }

public enum NotificationChannel { InApp, WebPush, Email }

public enum NotificationType { UpcomingReminder, Aired, ReleaseChanged, Test }

public enum ScheduledNotificationStatus { Pending, Enqueued, Sent, Cancelled, Skipped, Failed }

public enum OutboxStatus { Pending, Processing, Processed, Failed }

public enum ReleaseEventStatus { Pending, Processing, Processed, Failed }

public enum DeliveryStatus { Delivered, Failed, ExpiredSubscription }

public enum DeviceType { WebPush }

public enum ThemePreference { Dark, Light, System }

public enum RecommendationRelationType { Similar, Sequel, Prequel, SideStory, SpinOff }

public enum PersonalizedRecommendationMode { Personalized, EmptyWatchlist, FallbackCatalog }

public enum PersonalizedRecommendationReasonType { BecauseYouFollow, RelatedToFollowed, GenreMatch, CatalogPopular }


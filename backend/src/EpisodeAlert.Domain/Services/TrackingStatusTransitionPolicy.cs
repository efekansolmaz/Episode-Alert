using EpisodeAlert.Domain.Enums;

namespace EpisodeAlert.Domain.Services;

public enum EpisodeProgressAction
{
    MarkWatched,
    UnmarkWatched,
}

public sealed record TrackingStatusTransitionContext(
    TrackingStatus CurrentStatus,
    EpisodeProgressAction Action,
    bool AffectsRegularEpisode,
    string? ShowStatus,
    bool HasCompleteRegularSeasonSync,
    int TotalRegularEpisodes,
    int WatchedRegularEpisodes);

public sealed record TrackingStatusTransitionDecision(
    TrackingStatus PreviousStatus,
    TrackingStatus NextStatus)
{
    public bool Changed => PreviousStatus != NextStatus;
}

/// <summary>
/// Deterministic domain policy governing automatic <see cref="TrackingStatus"/> transitions triggered by
/// episode progress mutations. Season 0 specials never trigger transitions or block completion.
/// Dropped shows and unfollowed shows are never modified automatically.
/// </summary>
public static class TrackingStatusTransitionPolicy
{
    public static bool IsTerminalShowStatus(string? showStatus) =>
        string.Equals(showStatus, "ended", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(showStatus, "canceled", StringComparison.OrdinalIgnoreCase);

    public static TrackingStatusTransitionDecision Evaluate(TrackingStatusTransitionContext ctx)
    {
        var current = ctx.CurrentStatus;
        if (current == TrackingStatus.Dropped || !ctx.AffectsRegularEpisode)
        {
            return new TrackingStatusTransitionDecision(current, current);
        }

        if (ctx.Action == EpisodeProgressAction.MarkWatched)
        {
            var canAutoComplete =
                IsTerminalShowStatus(ctx.ShowStatus) &&
                ctx.HasCompleteRegularSeasonSync &&
                ctx.TotalRegularEpisodes > 0 &&
                ctx.WatchedRegularEpisodes >= ctx.TotalRegularEpisodes;

            var next = current switch
            {
                TrackingStatus.PlanToWatch => canAutoComplete ? TrackingStatus.Completed : TrackingStatus.Watching,
                TrackingStatus.Paused => canAutoComplete ? TrackingStatus.Completed : TrackingStatus.Watching,
                TrackingStatus.Watching => canAutoComplete ? TrackingStatus.Completed : TrackingStatus.Watching,
                TrackingStatus.Completed => TrackingStatus.Completed,
                _ => current,
            };

            return new TrackingStatusTransitionDecision(current, next);
        }

        if (ctx.Action == EpisodeProgressAction.UnmarkWatched)
        {
            var shouldReopen =
                current == TrackingStatus.Completed &&
                ctx.TotalRegularEpisodes > 0 &&
                ctx.WatchedRegularEpisodes < ctx.TotalRegularEpisodes;

            return new TrackingStatusTransitionDecision(
                current,
                shouldReopen ? TrackingStatus.Watching : current);
        }

        return new TrackingStatusTransitionDecision(current, current);
    }
}

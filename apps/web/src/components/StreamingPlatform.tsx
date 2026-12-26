import * as React from "react";
import { useTranslation } from "react-i18next";
import { Check, ExternalLink } from "lucide-react";
import type { AvailabilityType, PlatformDto } from "@episodealert/shared-types";
import { Badge } from "@/components/ui/primitives";
import { cn } from "@/lib/utils";
import { isSubscriptionIncludedMatch, type SavedServiceMatcher } from "@/lib/streamingServicesMatching";
import {
  AVAILABILITY_TYPE_ORDER,
  getPlatformMonogram,
  getPlatformStableKey,
  groupPlatformsByAvailability,
  normalizeAvailabilityType,
  toSafeHttpUrl,
  toSafeLogoUrl,
  type AvailabilityGroupKey,
  type PlatformAvailabilityEntry,
} from "./streamingPlatformUtils";

const AVAILABILITY_BADGE_VARIANTS: Record<
  AvailabilityGroupKey,
  "cyan" | "success" | "warning" | "default" | "muted"
> = {
  flatrate: "cyan",
  free: "success",
  ads: "warning",
  rent: "default",
  buy: "muted",
  other: "muted",
};

export function PlatformLogo({
  platform,
  size = "md",
  decorative = false,
  className,
}: {
  platform: Pick<PlatformDto, "name" | "logoUrl">;
  size?: "sm" | "md";
  decorative?: boolean;
  className?: string;
}) {
  const safeSrc = React.useMemo(() => toSafeLogoUrl(platform.logoUrl), [platform.logoUrl]);
  const [failed, setFailed] = React.useState(false);

  React.useEffect(() => {
    setFailed(false);
  }, [safeSrc]);

  const dimensions = size === "sm" ? { box: "h-5 w-5", px: 20 } : { box: "h-6 w-6", px: 24 };

  if (!safeSrc || failed) {
    return (
      <span
        aria-hidden={decorative ? true : undefined}
        role={decorative ? undefined : "img"}
        aria-label={decorative ? undefined : platform.name}
        className={cn(
          "inline-flex shrink-0 items-center justify-center rounded-md border border-[var(--border-subtle)] bg-violet-500/15 text-[10px] font-bold leading-none text-violet-800 dark:text-violet-200 select-none",
          dimensions.box,
          className,
        )}
      >
        {getPlatformMonogram(platform.name)}
      </span>
    );
  }

  return (
    <img
      src={safeSrc}
      alt={decorative ? "" : platform.name}
      aria-hidden={decorative ? true : undefined}
      width={dimensions.px}
      height={dimensions.px}
      loading="lazy"
      decoding="async"
      referrerPolicy="no-referrer"
      onError={() => setFailed(true)}
      className={cn(
        "shrink-0 rounded-md bg-slate-900/10 object-cover dark:bg-slate-800",
        dimensions.box,
        className,
      )}
    />
  );
}

export function StreamingPlatformBadge({
  platform,
  availabilityType,
  showAvailabilityLabel = false,
  isSavedSubscriptionMatch = false,
  size = "md",
  linkToWebsite = true,
  className,
}: {
  platform: PlatformDto;
  availabilityType?: AvailabilityType | string | null;
  showAvailabilityLabel?: boolean;
  isSavedSubscriptionMatch?: boolean;
  size?: "sm" | "md";
  linkToWebsite?: boolean;
  className?: string;
}) {
  const { t } = useTranslation("common");
  const normalizedType =
    availabilityType !== undefined && availabilityType !== null
      ? normalizeAvailabilityType(availabilityType)
      : null;
  const typeLabel = normalizedType ? t(`availabilityType.${normalizedType}`) : null;
  const safeWebsiteUrl = linkToWebsite ? toSafeHttpUrl(platform.websiteUrl) : null;

  const baseClass = cn(
    "inline-flex min-w-0 max-w-full items-center gap-2 rounded-xl border text-[var(--text-main)]",
    isSavedSubscriptionMatch
      ? "border-emerald-700! bg-emerald-500/12 dark:border-emerald-400! dark:bg-emerald-500/15"
      : "border-[var(--border-subtle)] bg-[var(--bg-secondary)]",
    size === "sm" ? "px-2 py-1 text-xs" : "px-2.5 py-1.5 text-xs",
    className,
  );

  const content = (
    <>
      <PlatformLogo platform={platform} size={size} decorative />
      <span className="truncate font-medium">{platform.name}</span>
      {isSavedSubscriptionMatch && (
        <span className="inline-flex shrink-0 items-center gap-1 rounded-full border border-emerald-700/40! bg-emerald-500/15 px-1.5 py-0.5 text-[10px] font-semibold text-emerald-900 dark:border-emerald-400/50! dark:text-emerald-200">
          <Check className="h-3 w-3 shrink-0" aria-hidden="true" />
          <span>{t("platforms.yourServiceBadge")}</span>
        </span>
      )}
      {showAvailabilityLabel && typeLabel && (
        <span className="shrink-0 rounded-full border border-[var(--border-subtle)] bg-[var(--bg-surface)] px-1.5 py-0.5 text-[10px] font-medium text-[var(--text-muted)]">
          {typeLabel}
        </span>
      )}
    </>
  );

  if (safeWebsiteUrl) {
    const ariaLabel = isSavedSubscriptionMatch
      ? showAvailabilityLabel && typeLabel
        ? t("platforms.openWebsiteSavedWithTypeAria", { name: platform.name, type: typeLabel })
        : t("platforms.openWebsiteSavedAria", { name: platform.name })
      : showAvailabilityLabel && typeLabel
        ? t("platforms.openWebsiteWithTypeAria", { name: platform.name, type: typeLabel })
        : t("platforms.openWebsiteAria", { name: platform.name });
    return (
      <a
        href={safeWebsiteUrl}
        target="_blank"
        rel="noopener noreferrer"
        aria-label={ariaLabel}
        data-saved-service-match={isSavedSubscriptionMatch ? "true" : undefined}
        className={cn(
          baseClass,
          isSavedSubscriptionMatch
            ? "transition-colors hover:border-emerald-800! hover:bg-emerald-500/20 focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500 dark:hover:border-emerald-300!"
            : "transition-colors hover:border-violet-500/50 hover:bg-[var(--bg-surface-hover)] focus-visible:outline-none focus-visible:ring-2 focus-visible:ring-violet-500",
        )}
      >
        {content}
        <ExternalLink className="h-3 w-3 shrink-0 text-[var(--text-muted)]" aria-hidden="true" />
      </a>
    );
  }

  return (
    <span className={baseClass} data-saved-service-match={isSavedSubscriptionMatch ? "true" : undefined}>
      {content}
      {isSavedSubscriptionMatch && <span className="sr-only"> — {t("platforms.savedServiceSrOnly")}</span>}
    </span>
  );
}

export function StreamingPlatformList({
  items,
  grouped = false,
  size = "md",
  linkToWebsite = true,
  maxVisible,
  savedServiceMatcher,
  className,
}: {
  items: readonly PlatformAvailabilityEntry[];
  grouped?: boolean;
  size?: "sm" | "md";
  linkToWebsite?: boolean;
  maxVisible?: number;
  savedServiceMatcher?: SavedServiceMatcher | null;
  className?: string;
}) {
  const { t } = useTranslation("common");
  const groupIdPrefix = React.useId();

  const groups = React.useMemo(() => groupPlatformsByAvailability(items), [items]);
  const dedupedFlat = React.useMemo(() => {
    const rankByType = (value: AvailabilityType | string | null | undefined): number => {
      const normalized = normalizeAvailabilityType(value);
      const idx = AVAILABILITY_TYPE_ORDER.indexOf(normalized as (typeof AVAILABILITY_TYPE_ORDER)[number]);
      return idx === -1 ? AVAILABILITY_TYPE_ORDER.length : idx;
    };

    const byKey = new Map<string, PlatformAvailabilityEntry>();
    for (const item of items) {
      if (!item?.platform) continue;
      const stableKey = getPlatformStableKey(item.platform);
      const existing = byKey.get(stableKey);
      if (!existing || rankByType(item.availabilityType) < rankByType(existing.availabilityType)) {
        byKey.set(stableKey, item);
      }
    }

    const deduped = Array.from(byKey.values());
    if (!savedServiceMatcher) {
      return deduped;
    }

    return [
      ...deduped.filter((entry) => isSubscriptionIncludedMatch(entry, savedServiceMatcher)),
      ...deduped.filter((entry) => !isSubscriptionIncludedMatch(entry, savedServiceMatcher)),
    ];
  }, [items, savedServiceMatcher]);

  if (items.length === 0) return null;

  if (grouped) {
    return (
      <div role="region" aria-label={t("platforms.groupsAria")} className={cn("space-y-3", className)}>
        {groups.map((group) => {
          const headingId = `${groupIdPrefix}-${group.type}`;
          const orderedItems =
            group.type === "flatrate" && savedServiceMatcher
              ? [
                  ...group.items.filter((entry) => isSubscriptionIncludedMatch(entry, savedServiceMatcher)),
                  ...group.items.filter((entry) => !isSubscriptionIncludedMatch(entry, savedServiceMatcher)),
                ]
              : group.items;
          const isPaidAddonGroup = group.type === "rent" || group.type === "buy";

          return (
            <div key={group.type} className="space-y-2">
              <div className="flex flex-wrap items-center gap-2">
                <Badge id={headingId} variant={AVAILABILITY_BADGE_VARIANTS[group.type]}>
                  {t(`availabilityType.${group.type}`)}
                </Badge>
                {isPaidAddonGroup && (
                  <span className="text-[11px] text-[var(--text-muted)]">
                    {t("platforms.additionalPaymentHint")}
                  </span>
                )}
              </div>
              <ul aria-labelledby={headingId} className="flex flex-wrap gap-2">
                {orderedItems.map((entry) => {
                  const isMatch =
                    group.type === "flatrate" && isSubscriptionIncludedMatch(entry, savedServiceMatcher);
                  return (
                    <li
                      key={`${group.type}-${getPlatformStableKey(entry.platform)}`}
                      className="min-w-0 max-w-full"
                    >
                      <StreamingPlatformBadge
                        platform={entry.platform}
                        showAvailabilityLabel={false}
                        isSavedSubscriptionMatch={isMatch}
                        size={size}
                        linkToWebsite={linkToWebsite}
                      />
                    </li>
                  );
                })}
              </ul>
            </div>
          );
        })}
      </div>
    );
  }

  const limit = maxVisible !== undefined && maxVisible > 0 ? maxVisible : dedupedFlat.length;
  const visible = dedupedFlat.slice(0, limit);
  const overflow = Math.max(0, dedupedFlat.length - visible.length);

  return (
    <ul aria-label={t("platforms.listAria")} className={cn("flex flex-wrap items-center gap-1.5", className)}>
      {visible.map((entry) => (
        <li key={getPlatformStableKey(entry.platform)} className="min-w-0 max-w-full">
          <StreamingPlatformBadge
            platform={entry.platform}
            availabilityType={entry.availabilityType}
            showAvailabilityLabel={false}
            isSavedSubscriptionMatch={isSubscriptionIncludedMatch(entry, savedServiceMatcher)}
            size={size}
            linkToWebsite={linkToWebsite}
          />
        </li>
      ))}
      {overflow > 0 && (
        <li>
          <Badge variant="muted">
            <span aria-hidden="true">{t("platforms.moreCount", { count: overflow })}</span>
            <span className="sr-only">{t("platforms.moreCountAria", { count: overflow })}</span>
          </Badge>
        </li>
      )}
    </ul>
  );
}

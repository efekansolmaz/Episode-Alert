import * as React from "react";
import { useLocation, useNavigate } from "react-router";
import { useTranslation } from "react-i18next";
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query";
import {
  Bell,
  CheckCircle2,
  Globe2,
  Laptop,
  LogOut,
  Moon,
  Send,
  ShieldAlert,
  Sun,
  Trash2,
} from "lucide-react";
import { toast } from "sonner";
import { ApiError } from "@episodealert/api-client";
import type {
  Language,
  NotificationChannel,
  NotificationPreferencesDto,
  PreferencesDto,
  ThemePreference,
} from "@episodealert/shared-types";
import { useAuth } from "@/lib/auth";
import { setAppLanguage } from "@/lib/i18n";
import {
  api,
  applyTheme,
  detectBrowserTimeZone,
  formatInstant,
  getSupportedTimeZones,
  urlBase64ToUint8Array,
} from "@/lib/utils";
import { Badge, Button, Card, Input, Select, Skeleton, Switch } from "@/components/ui/primitives";
import { ErrorBlock } from "@/components/shared";
import { ReminderRulesManager } from "@/features/notifications/NotificationsPage";
import { CalendarAndExportCards } from "@/features/settings/CalendarAndExportCards";
import { EmailNotificationsSection } from "@/features/settings/EmailNotificationsSection";
import { StreamingServicesCard } from "@/features/settings/StreamingServicesCard";

export function SettingsPage() {
  const { t, i18n } = useTranslation(["settings", "common"]);
  const { user, profile, preferences, primaryCountry, logout, isSigningOut, refreshProfile } = useAuth();
  const queryClient = useQueryClient();
  const navigate = useNavigate();
  const location = useLocation();
  const lang = (i18n.language?.startsWith("tr") ? "tr" : "en") as Language;

  React.useEffect(() => {
    const hashId =
      location.hash === "#streaming-services"
        ? "streaming-services"
        : location.hash === "#email-notifications"
          ? "email-notifications"
          : null;
    if (!hashId) return;
    const target = document.getElementById(hashId);
    if (!target || typeof target.scrollIntoView !== "function") return;
    const prefersReducedMotion =
      typeof window !== "undefined" &&
      typeof window.matchMedia === "function" &&
      window.matchMedia("(prefers-reduced-motion: reduce)").matches;
    target.scrollIntoView({ behavior: prefersReducedMotion ? "auto" : "smooth", block: "start" });
  }, [location.hash]);

  const [displayName, setDisplayName] = React.useState(user?.displayName ?? "");
  const [currentPassword, setCurrentPassword] = React.useState("");
  const [newPassword, setNewPassword] = React.useState("");
  const [primaryRegion, setPrimaryRegion] = React.useState(primaryCountry);
  const [additionalRegions, setAdditionalRegions] = React.useState<string[]>(
    profile?.regions.filter((r) => !r.isPrimary).map((r) => r.countryCode) ?? [],
  );
  const [prefs, setPrefs] = React.useState<PreferencesDto>(preferences);
  const [statusMessage, setStatusMessage] = React.useState<string | null>(null);
  const [errorMessage, setErrorMessage] = React.useState<string | null>(null);
  const [deletePassword, setDeletePassword] = React.useState("");
  const [deleteConfirmOpen, setDeleteConfirmOpen] = React.useState(false);
  const [deleteError, setDeleteError] = React.useState<string | null>(null);
  const [revokingFamilyIds, setRevokingFamilyIds] = React.useState<Set<string>>(() => new Set());
  const [deletingDeviceIds, setDeletingDeviceIds] = React.useState<Set<string>>(() => new Set());
  const [isEnablingPush, setIsEnablingPush] = React.useState(false);
  const deleteTriggerRef = React.useRef<HTMLButtonElement | null>(null);
  const deleteCancelRef = React.useRef<HTMLButtonElement | null>(null);

  React.useEffect(() => {
    if (!deleteConfirmOpen) return;
    deleteCancelRef.current?.focus();
    const onKeyDown = (e: KeyboardEvent) => {
      if (e.key === "Escape") {
        setDeleteConfirmOpen(false);
        deleteTriggerRef.current?.focus();
      }
    };
    window.addEventListener("keydown", onKeyDown);
    return () => window.removeEventListener("keydown", onKeyDown);
  }, [deleteConfirmOpen]);

  React.useEffect(() => {
    if (user?.displayName) setDisplayName(user.displayName);
  }, [user?.displayName]);

  React.useEffect(() => {
    setPrefs(preferences);
  }, [preferences]);

  React.useEffect(() => {
    if (profile) {
      const p = profile.regions.find((r) => r.isPrimary)?.countryCode ?? preferences.defaultCountryCode;
      setPrimaryRegion(p);
      setAdditionalRegions(profile.regions.filter((r) => !r.isPrimary).map((r) => r.countryCode));
    }
  }, [profile, preferences.defaultCountryCode]);

  const regionsQuery = useQuery({
    queryKey: ["regions"],
    queryFn: () => api.regions.list(),
    staleTime: 300_000,
  });

  const notifPrefsQuery = useQuery({
    queryKey: ["notifications", "preferences"],
    queryFn: () => api.notifications.preferences(),
  });

  const devicesQuery = useQuery({
    queryKey: ["notifications", "devices"],
    queryFn: () => api.notifications.devices(),
  });

  const pushConfigQuery = useQuery({
    queryKey: ["notifications", "push-config"],
    queryFn: () => api.notifications.pushConfig(),
  });

  const emailConfigQuery = useQuery({
    queryKey: ["notifications", "email-config"],
    queryFn: () => api.notifications.emailConfig(),
  });

  const sessionsQuery = useQuery({
    queryKey: ["auth", "sessions"],
    queryFn: () => api.auth.sessions(),
    enabled: Boolean(user),
  });

  const [notifPrefs, setNotifPrefs] = React.useState<NotificationPreferencesDto>({
    enabled: true,
    channels: ["in_app"],
    airedNotificationsEnabled: true,
    releaseChangeNotificationsEnabled: true,
    quietHoursEnabled: preferences.quietHoursEnabled,
    quietHoursStart: preferences.quietHoursStart,
    quietHoursEnd: preferences.quietHoursEnd,
  });

  React.useEffect(() => {
    if (notifPrefsQuery.data) {
      setNotifPrefs(notifPrefsQuery.data);
    }
  }, [notifPrefsQuery.data]);

  const flashSaved = (msg?: string) => {
    setErrorMessage(null);
    setStatusMessage(msg ?? t("settings:savedToast"));
    window.setTimeout(() => setStatusMessage(null), 4000);
  };

  const updateProfileMutation = useMutation({
    mutationFn: () => api.users.updateProfile(displayName),
    onSuccess: async () => {
      await refreshProfile();
      flashSaved();
    },
    onError: (err) => setErrorMessage(err instanceof ApiError ? err.message : "Update failed."),
  });

  const changePasswordMutation = useMutation({
    mutationFn: () => api.auth.changePassword({ currentPassword, newPassword }),
    onSuccess: () => {
      setErrorMessage(null);
      setCurrentPassword("");
      setNewPassword("");
      void queryClient.invalidateQueries({ queryKey: ["auth", "sessions"] });
      flashSaved(t("settings:account.passwordUpdated"));
    },
    onError: (err) => setErrorMessage(err instanceof ApiError ? err.message : "Password change failed."),
  });

  const savePreferencesMutation = useMutation({
    mutationFn: (next: PreferencesDto) => api.users.updatePreferences(next),
    onSuccess: async (updated) => {
      applyTheme(updated.preferences.theme);
      setAppLanguage(updated.preferences.language);
      await refreshProfile();
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ["calendar"] }),
        queryClient.invalidateQueries({ queryKey: ["watchlist"] }),
        queryClient.invalidateQueries({ queryKey: ["progress", "up-next"] }),
        queryClient.invalidateQueries({ queryKey: ["shows"] }),
        queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] }),
        queryClient.invalidateQueries({ queryKey: ["notifications", "preferences"] }),
      ]);
      flashSaved();
    },
    onError: (err) => setErrorMessage(err instanceof ApiError ? err.message : "Preferences update failed."),
  });

  const saveRegionsMutation = useMutation({
    mutationFn: () =>
      api.users.updateRegions({
        primary: primaryRegion,
        additional: additionalRegions.filter((c) => c !== primaryRegion),
      }),
    onSuccess: async () => {
      setPrefs((prev) => ({ ...prev, defaultCountryCode: primaryRegion }));
      await refreshProfile();
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ["calendar"] }),
        queryClient.invalidateQueries({ queryKey: ["watchlist"] }),
        queryClient.invalidateQueries({ queryKey: ["progress", "up-next"] }),
        queryClient.invalidateQueries({ queryKey: ["shows"] }),
        queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] }),
      ]);
      flashSaved();
    },
    onError: (err) => setErrorMessage(err instanceof ApiError ? err.message : "Regions update failed."),
  });

  const saveNotifPrefsMutation = useMutation({
    mutationFn: (next: NotificationPreferencesDto) => api.notifications.updatePreferences(next),
    onSuccess: async (updated) => {
      setNotifPrefs(updated);
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ["notifications", "preferences"] }),
        queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] }),
        queryClient.invalidateQueries({ queryKey: ["notifications", "email-config"] }),
      ]);
      await refreshProfile();
      flashSaved();
    },
    onError: (err) => {
      if (err instanceof ApiError && err.code === "email_not_verified") {
        setNotifPrefs((prev) =>
          notifPrefsQuery.data
            ? notifPrefsQuery.data
            : { ...prev, channels: prev.channels.filter((c) => c !== "email") },
        );
        void Promise.all([
          queryClient.invalidateQueries({ queryKey: ["notifications", "email-config"] }),
          queryClient.invalidateQueries({ queryKey: ["notifications", "preferences"] }),
        ]);
      }
      const msg =
        err instanceof ApiError && err.code === "email_not_verified"
          ? t("settings:email.errors.notVerified")
          : err instanceof ApiError
            ? err.message
            : t("settings:notifications.saveError");
      setErrorMessage(msg);
      toast.error(msg);
    },
  });

  const testNotifMutation = useMutation({
    mutationFn: () => api.notifications.sendTest(),
    onSuccess: () => {
      void queryClient.invalidateQueries({ queryKey: ["unread-count"] });
      void queryClient.invalidateQueries({ queryKey: ["notifications", "history"] });
      flashSaved(t("settings:notifications.testSent"));
    },
    onError: (err) => {
      const msg = err instanceof ApiError ? err.message : t("settings:notifications.testError");
      setErrorMessage(msg);
      toast.error(msg);
    },
  });

  const deleteDeviceMutation = useMutation({
    mutationFn: async (id: string) => {
      const currentDevices = devicesQuery.data ?? [];
      const targetDevice = currentDevices.find((d) => d.id === id);
      const shouldUnsubscribeBrowser =
        currentDevices.length <= 1 ||
        (Boolean(targetDevice?.userAgent) && targetDevice?.userAgent === navigator.userAgent);

      setDeletingDeviceIds((prev) => new Set(prev).add(id));
      try {
        await api.notifications.deleteDevice(id);
        if (shouldUnsubscribeBrowser && typeof navigator !== "undefined" && "serviceWorker" in navigator) {
          try {
            const reg =
              typeof navigator.serviceWorker.getRegistration === "function"
                ? await navigator.serviceWorker.getRegistration()
                : await Promise.race([
                    navigator.serviceWorker.ready,
                    new Promise<null>((resolve) => window.setTimeout(() => resolve(null), 500)),
                  ]);
            const sub = reg && "pushManager" in reg ? await reg.pushManager.getSubscription() : null;
            if (sub) {
              await sub.unsubscribe();
            }
          } catch {
            // Best-effort browser unsubscribe; server device record has already been deleted.
          }
        }
      } finally {
        setDeletingDeviceIds((prev) => {
          const next = new Set(prev);
          next.delete(id);
          return next;
        });
      }
    },
    onSuccess: () => void queryClient.invalidateQueries({ queryKey: ["notifications", "devices"] }),
    onError: (err) => {
      const msg = err instanceof ApiError ? err.message : t("settings:notifications.deleteDeviceError");
      setErrorMessage(msg);
      toast.error(msg);
    },
  });

  const exitToLanding = React.useCallback(() => {
    navigate("/", { replace: true });
    React.startTransition(() => {
      api.clearSession();
    });
  }, [navigate]);

  const revokeSessionMutation = useMutation({
    mutationFn: async ({ familyId, isCurrent }: { familyId: string; isCurrent: boolean }) => {
      setRevokingFamilyIds((prev) => new Set(prev).add(familyId));
      try {
        await api.auth.revokeSession(familyId);
        return { isCurrent };
      } finally {
        setRevokingFamilyIds((prev) => {
          const next = new Set(prev);
          next.delete(familyId);
          return next;
        });
      }
    },
    onSuccess: ({ isCurrent }) => {
      if (isCurrent) {
        exitToLanding();
        return;
      }
      void queryClient.invalidateQueries({ queryKey: ["auth", "sessions"] });
      flashSaved(t("settings:sessions.revoked"));
    },
    onError: (err) => {
      const msg = err instanceof ApiError ? err.message : t("settings:sessions.revokeError");
      setErrorMessage(msg);
      toast.error(msg);
    },
  });

  const logoutAllMutation = useMutation({
    mutationFn: () => api.auth.logoutAll({ deferSessionClear: true }),
    onSuccess: () => {
      exitToLanding();
    },
    onError: (err) => {
      const msg = err instanceof ApiError ? err.message : t("settings:sessions.logoutAllError");
      setErrorMessage(msg);
      toast.error(msg);
    },
  });

  const deleteAccountMutation = useMutation({
    mutationFn: (password: string) => api.users.deleteAccount(password, { deferSessionClear: true }),
    onSuccess: () => {
      setDeleteError(null);
      setDeleteConfirmOpen(false);
      setDeletePassword("");
      exitToLanding();
    },
    onError: (err) => {
      setDeleteConfirmOpen(false);
      const msg = err instanceof ApiError ? err.message : t("settings:dangerZone.errorFallback");
      setDeleteError(msg);
      toast.error(msg);
    },
  });

  const handleLanguageChange = (lang: Language) => {
    setAppLanguage(lang);
    const next = { ...prefs, language: lang };
    setPrefs(next);
    savePreferencesMutation.mutate(next);
  };

  const handleThemeChange = (theme: ThemePreference) => {
    applyTheme(theme);
    const next = { ...prefs, theme };
    setPrefs(next);
    savePreferencesMutation.mutate(next);
  };

  const handleEnableWebPush = async () => {
    setErrorMessage(null);
    if (
      typeof window === "undefined" ||
      !("serviceWorker" in navigator) ||
      !("PushManager" in window) ||
      !("Notification" in window)
    ) {
      const msg = t("settings:notifications.webPushUnsupported");
      setErrorMessage(msg);
      toast.error(msg);
      return;
    }

    const pubKey = pushConfigQuery.data?.publicKey;
    if (!pushConfigQuery.data?.enabled || !pubKey) {
      const msg = t("settings:notifications.webPushNotConfigured");
      setErrorMessage(msg);
      toast.error(msg);
      return;
    }

    setIsEnablingPush(true);
    try {
      const perm = await Notification.requestPermission();
      if (perm !== "granted") {
        const msg = t("settings:notifications.webPushDenied");
        setErrorMessage(msg);
        toast.error(msg);
        return;
      }

      const reg = await navigator.serviceWorker.ready;
      const sub = await reg.pushManager.subscribe({
        userVisibleOnly: true,
        applicationServerKey: urlBase64ToUint8Array(pubKey),
      });
      const json = sub.toJSON();
      await api.notifications.registerDevice({
        deviceType: "web_push",
        endpoint: sub.endpoint,
        keys: {
          p256dh: json.keys?.p256dh ?? "",
          auth: json.keys?.auth ?? "",
        },
        userAgent: navigator.userAgent,
      });
      await Promise.all([
        queryClient.invalidateQueries({ queryKey: ["notifications", "devices"] }),
        queryClient.invalidateQueries({ queryKey: ["notifications", "preferences"] }),
        queryClient.invalidateQueries({ queryKey: ["notifications", "upcoming"] }),
        queryClient.invalidateQueries({ queryKey: ["notifications", "history"] }),
      ]);
      flashSaved();
    } catch (err) {
      const msg = err instanceof ApiError ? err.message : t("settings:notifications.webPushSubscribeError");
      setErrorMessage(msg);
      toast.error(msg);
    } finally {
      setIsEnablingPush(false);
    }
  };

  const timeZones = React.useMemo(() => getSupportedTimeZones(prefs.timeZone), [prefs.timeZone]);

  const toggleAdditionalCountry = (code: string) => {
    setAdditionalRegions((prev) =>
      prev.includes(code) ? prev.filter((c) => c !== code) : [...prev, code].slice(0, 10),
    );
  };

  return (
    <div className="space-y-8">
      <div className="flex flex-wrap items-center justify-between gap-3">
        <div>
          <h1 className="text-2xl font-bold tracking-tight sm:text-3xl">{t("settings:title")}</h1>
          <p className="mt-1 text-sm text-[var(--text-muted)]">{t("settings:subtitle")}</p>
        </div>
        <Button variant="outline" size="sm" disabled={isSigningOut} onClick={() => void logout()}>
          <LogOut className="h-4 w-4" />
          {t("common:nav.signOut")}
        </Button>
      </div>

      {statusMessage && (
        <div
          role="status"
          className="flex items-center gap-2 rounded-xl border border-emerald-500/40 bg-emerald-500/10 px-4 py-3 text-xs font-medium text-emerald-800 dark:text-emerald-300"
        >
          <CheckCircle2 className="h-4 w-4 shrink-0" />
          <span>{statusMessage}</span>
        </div>
      )}
      {errorMessage && (
        <div
          role="alert"
          className="rounded-xl border border-red-500/40 bg-red-500/10 px-4 py-3 text-xs text-red-700 dark:text-red-300"
        >
          {errorMessage}
        </div>
      )}

      {/* Language & Appearance */}
      <div className="grid gap-6 md:grid-cols-2">
        <Card className="p-6 space-y-4">
          <div className="flex items-center gap-2">
            <Globe2 className="h-5 w-5 text-cyan-800 dark:text-cyan-400" aria-hidden="true" />
            <h2 className="text-base font-bold">{t("settings:language.title")}</h2>
          </div>
          <div className="flex gap-2">
            <Button
              variant={prefs.language === "en" ? "default" : "secondary"}
              onClick={() => handleLanguageChange("en")}
            >
              {t("settings:language.english")}
            </Button>
            <Button
              variant={prefs.language === "tr" ? "default" : "secondary"}
              onClick={() => handleLanguageChange("tr")}
            >
              {t("settings:language.turkish")}
            </Button>
          </div>
        </Card>

        <Card className="p-6 space-y-4">
          <div className="flex items-center gap-2">
            <Moon className="h-5 w-5 text-violet-700 dark:text-violet-400" aria-hidden="true" />
            <h2 className="text-base font-bold">{t("settings:appearance.title")}</h2>
          </div>
          <div className="flex flex-wrap gap-2">
            {(["dark", "light", "system"] as const).map((th) => (
              <Button
                key={th}
                variant={prefs.theme === th ? "default" : "secondary"}
                onClick={() => handleThemeChange(th)}
              >
                {th === "light" ? <Sun className="h-4 w-4" /> : <Moon className="h-4 w-4" />}
                {t(`settings:appearance.${th}`)}
              </Button>
            ))}
          </div>
        </Card>
      </div>

      {/* Region & Timezone */}
      <div className="grid gap-6 md:grid-cols-2">
        <Card className="p-6 space-y-4">
          <div>
            <h2 className="text-base font-bold">{t("settings:region.title")}</h2>
            <p className="text-xs text-[var(--text-muted)]">{t("settings:region.subtitle")}</p>
          </div>
          <div>
            <label htmlFor="primary-country" className="block text-xs font-medium text-[var(--text-muted)]">
              {t("settings:region.primaryCountry")}
            </label>
            <Select
              id="primary-country"
              value={primaryRegion}
              onChange={(e) => setPrimaryRegion(e.target.value)}
              className="mt-1 w-full"
            >
              {(regionsQuery.data && regionsQuery.data.length > 0
                ? regionsQuery.data
                : [{ code: primaryRegion || "US", name: primaryRegion || "US" }]
              ).map((r) => (
                <option key={r.code} value={r.code}>
                  {r.name === r.code ? r.code : `${r.name} (${r.code})`}
                </option>
              ))}
            </Select>
          </div>

          <div>
            <label
              htmlFor="add-additional-country"
              className="block text-xs font-medium text-[var(--text-muted)]"
            >
              {t("settings:region.additionalCountries")}
            </label>
            <div className="mt-2 flex flex-wrap gap-1.5">
              {additionalRegions
                .filter((code) => code !== primaryRegion)
                .map((code) => {
                  const regionName = regionsQuery.data?.find((r) => r.code === code)?.name;
                  return (
                    <button
                      key={code}
                      type="button"
                      onClick={() => toggleAdditionalCountry(code)}
                      aria-label={`${t("common:actions.remove")} ${code}`}
                      className="inline-flex items-center gap-1 rounded-lg border border-violet-500 bg-violet-600/20 px-2.5 py-1 text-xs font-medium text-violet-800 dark:text-violet-200 cursor-pointer hover:bg-violet-600/30"
                    >
                      <span>{regionName ? `${regionName} (${code})` : code}</span>
                      <span aria-hidden="true">×</span>
                    </button>
                  );
                })}
            </div>
            <Select
              id="add-additional-country"
              aria-label={t("settings:region.additionalCountries")}
              value=""
              onChange={(e) => {
                const selected = e.target.value;
                if (selected && selected !== primaryRegion && !additionalRegions.includes(selected)) {
                  toggleAdditionalCountry(selected);
                }
              }}
              className="mt-2 w-full"
            >
              <option value="">{t("common:actions.add")}...</option>
              {(regionsQuery.data ?? [])
                .filter((r) => r.code !== primaryRegion && !additionalRegions.includes(r.code))
                .map((r) => (
                  <option key={r.code} value={r.code}>
                    {r.name} ({r.code})
                  </option>
                ))}
            </Select>
          </div>

          <Button
            size="sm"
            disabled={saveRegionsMutation.isPending}
            onClick={() => saveRegionsMutation.mutate()}
          >
            {t("common:actions.save")}
          </Button>
        </Card>

        <Card className="p-6 space-y-4">
          <div>
            <h2 className="text-base font-bold">{t("settings:timezone.title")}</h2>
            <p className="text-xs text-[var(--text-muted)]">{t("settings:timezone.subtitle")}</p>
          </div>

          <div>
            <label htmlFor="tz-select" className="block text-xs font-medium text-[var(--text-muted)]">
              IANA Timezone
            </label>
            <Select
              id="tz-select"
              value={prefs.timeZone}
              onChange={(e) => setPrefs({ ...prefs, timeZone: e.target.value })}
              className="mt-1 w-full"
            >
              {timeZones.map((tz) => (
                <option key={tz} value={tz}>
                  {tz}
                </option>
              ))}
            </Select>
          </div>

          <div>
            <label
              htmlFor="default-cal-country"
              className="block text-xs font-medium text-[var(--text-muted)]"
            >
              {t("settings:region.defaultCalendarCountry")}
            </label>
            <Select
              id="default-cal-country"
              value={prefs.defaultCountryCode}
              onChange={(e) => setPrefs({ ...prefs, defaultCountryCode: e.target.value })}
              className="mt-1 w-full"
            >
              {(regionsQuery.data && regionsQuery.data.length > 0
                ? regionsQuery.data
                : [{ code: prefs.defaultCountryCode || "US", name: prefs.defaultCountryCode || "US" }]
              ).map((r) => (
                <option key={r.code} value={r.code}>
                  {r.name === r.code ? r.code : `${r.name} (${r.code})`}
                </option>
              ))}
            </Select>
          </div>

          <div className="flex flex-wrap gap-2">
            <Button
              variant="secondary"
              size="sm"
              onClick={() => setPrefs({ ...prefs, timeZone: detectBrowserTimeZone() })}
            >
              {t("settings:timezone.detectButton")}
            </Button>
            <Button
              size="sm"
              disabled={savePreferencesMutation.isPending}
              onClick={() => savePreferencesMutation.mutate(prefs)}
            >
              {t("common:actions.save")}
            </Button>
          </div>
        </Card>
      </div>

      {/* My Streaming Services */}
      <StreamingServicesCard regions={regionsQuery.data} regionsLoading={regionsQuery.isLoading} />

      {/* Notification Preferences & Web Push */}
      <Card id="notification-preferences" className="p-6 space-y-5">
        <div className="flex items-center gap-2">
          <Bell className="h-5 w-5 text-violet-700 dark:text-violet-400" aria-hidden="true" />
          <h2 className="text-base font-bold">{t("settings:notifications.title")}</h2>
        </div>

        <div className="space-y-3 text-sm">
          <label className="flex items-center justify-between gap-4 cursor-pointer">
            <span>{t("settings:notifications.masterToggle")}</span>
            <Switch
              checked={notifPrefs.enabled}
              aria-label={t("settings:notifications.masterToggle")}
              onCheckedChange={(checked) => setNotifPrefs({ ...notifPrefs, enabled: checked })}
            />
          </label>

          <label className="flex items-center justify-between gap-4 cursor-pointer">
            <span>{t("settings:notifications.webPushChannelToggle")}</span>
            <Switch
              checked={notifPrefs.channels.includes("web_push")}
              aria-label={t("settings:notifications.webPushChannelToggle")}
              onCheckedChange={(checked) => {
                const base = notifPrefs.channels.filter((c) => c !== "web_push");
                const nextChannels: NotificationChannel[] = checked
                  ? Array.from(new Set<NotificationChannel>(["in_app", ...base, "web_push"]))
                  : base.length > 0
                    ? base
                    : ["in_app"];
                setNotifPrefs({ ...notifPrefs, channels: nextChannels });
              }}
            />
          </label>

          <div className="space-y-1">
            <label className="flex items-center justify-between gap-4 cursor-pointer">
              <span>{t("settings:notifications.emailChannelToggle")}</span>
              <Switch
                checked={notifPrefs.channels.includes("email")}
                aria-label={t("settings:notifications.emailChannelToggle")}
                disabled={Boolean(
                  emailConfigQuery.data?.requireVerifiedEmail &&
                  !emailConfigQuery.data.emailConfirmed &&
                  !notifPrefs.channels.includes("email"),
                )}
                aria-describedby={
                  emailConfigQuery.data?.requireVerifiedEmail &&
                  !emailConfigQuery.data.emailConfirmed &&
                  !notifPrefs.channels.includes("email")
                    ? "email-channel-verify-hint"
                    : undefined
                }
                onCheckedChange={(checked) => {
                  const base = notifPrefs.channels.filter((c) => c !== "email");
                  const nextChannels: NotificationChannel[] = checked
                    ? Array.from(new Set<NotificationChannel>(["in_app", ...base, "email"]))
                    : base.length > 0
                      ? base
                      : ["in_app"];
                  setNotifPrefs({ ...notifPrefs, channels: nextChannels });
                }}
              />
            </label>
            {emailConfigQuery.data?.requireVerifiedEmail &&
              !emailConfigQuery.data.emailConfirmed &&
              !notifPrefs.channels.includes("email") && (
                <p id="email-channel-verify-hint" className="text-xs text-[var(--text-muted)]">
                  {t("settings:notifications.emailChannelVerifyHint")}
                </p>
              )}
          </div>

          <label className="flex items-center justify-between gap-4 cursor-pointer">
            <span>{t("settings:notifications.airedToggle")}</span>
            <Switch
              checked={notifPrefs.airedNotificationsEnabled}
              aria-label={t("settings:notifications.airedToggle")}
              onCheckedChange={(checked) =>
                setNotifPrefs({ ...notifPrefs, airedNotificationsEnabled: checked })
              }
            />
          </label>

          <label className="flex items-center justify-between gap-4 cursor-pointer">
            <span>{t("settings:notifications.releaseChangeToggle")}</span>
            <Switch
              checked={notifPrefs.releaseChangeNotificationsEnabled}
              aria-label={t("settings:notifications.releaseChangeToggle")}
              onCheckedChange={(checked) =>
                setNotifPrefs({ ...notifPrefs, releaseChangeNotificationsEnabled: checked })
              }
            />
          </label>

          <label className="flex items-center justify-between gap-4 cursor-pointer">
            <span>{t("settings:notifications.quietHoursToggle")}</span>
            <Switch
              checked={notifPrefs.quietHoursEnabled}
              aria-label={t("settings:notifications.quietHoursToggle")}
              onCheckedChange={(checked) => setNotifPrefs({ ...notifPrefs, quietHoursEnabled: checked })}
            />
          </label>

          {notifPrefs.quietHoursEnabled && (
            <div className="flex flex-wrap items-center gap-4 pt-1">
              <div>
                <label htmlFor="qh-start" className="block text-xs text-[var(--text-muted)]">
                  {t("settings:notifications.quietHoursStart")}
                </label>
                <Input
                  id="qh-start"
                  type="time"
                  value={notifPrefs.quietHoursStart}
                  onChange={(e) => setNotifPrefs({ ...notifPrefs, quietHoursStart: e.target.value })}
                  className="mt-1 w-32"
                />
              </div>
              <div>
                <label htmlFor="qh-end" className="block text-xs text-[var(--text-muted)]">
                  {t("settings:notifications.quietHoursEnd")}
                </label>
                <Input
                  id="qh-end"
                  type="time"
                  value={notifPrefs.quietHoursEnd}
                  onChange={(e) => setNotifPrefs({ ...notifPrefs, quietHoursEnd: e.target.value })}
                  className="mt-1 w-32"
                />
              </div>
            </div>
          )}
        </div>

        <div className="flex flex-wrap items-center gap-2 pt-2">
          <Button
            size="sm"
            disabled={saveNotifPrefsMutation.isPending}
            onClick={() => saveNotifPrefsMutation.mutate(notifPrefs)}
          >
            {t("common:actions.save")}
          </Button>
          <Button
            variant="secondary"
            size="sm"
            disabled={testNotifMutation.isPending}
            onClick={() => testNotifMutation.mutate()}
          >
            <Send className="h-4 w-4" />
            {t("settings:notifications.sendTest")}
          </Button>
        </div>

        {/* Web Push subscription */}
        <div className="border-t border-[var(--border-subtle)] pt-4 space-y-3">
          <div>
            <h3 className="text-sm font-semibold">{t("settings:notifications.webPushTitle")}</h3>
            <p className="text-xs text-[var(--text-muted)]">{t("settings:notifications.webPushDesc")}</p>
          </div>
          <Button
            variant="secondary"
            size="sm"
            disabled={isEnablingPush || pushConfigQuery.isLoading}
            onClick={() => void handleEnableWebPush()}
          >
            {isEnablingPush
              ? t("settings:notifications.enablingWebPush")
              : t("settings:notifications.enableWebPush")}
          </Button>
          {devicesQuery.data && devicesQuery.data.length > 0 && (
            <div className="space-y-1.5 pt-2">
              <p className="text-xs font-medium text-[var(--text-muted)]">
                {t("settings:notifications.registeredDevices")}
              </p>
              {devicesQuery.data.map((d) => (
                <div
                  key={d.id}
                  className="flex items-center justify-between rounded-lg border border-[var(--border-subtle)] bg-[var(--bg-secondary)] px-3 py-2 text-xs"
                >
                  <div className="flex items-center gap-2">
                    <Badge variant={d.isActive ? "success" : "muted"}>
                      {d.isActive
                        ? t("settings:notifications.deviceActive")
                        : t("settings:notifications.deviceInactive")}
                    </Badge>
                    <span className="truncate max-w-xs">{d.userAgent || d.deviceType}</span>
                  </div>
                  <Button
                    variant="ghost"
                    size="icon"
                    aria-label={t("common:actions.delete")}
                    disabled={deletingDeviceIds.has(d.id)}
                    onClick={() => deleteDeviceMutation.mutate(d.id)}
                  >
                    <Trash2 className="h-3.5 w-3.5 text-red-700 dark:text-red-400" aria-hidden="true" />
                  </Button>
                </div>
              ))}
            </div>
          )}
        </div>

        {/* Email verification, delivery status & independent recovery */}
        <EmailNotificationsSection
          userEmail={user?.email}
          timeZone={preferences.timeZone}
          lang={lang}
          emailConfig={emailConfigQuery.data}
          isLoading={emailConfigQuery.isLoading}
          isError={emailConfigQuery.isError}
          onRetry={() => void emailConfigQuery.refetch()}
        />
      </Card>

      {/* Inline reminder rules management */}
      <ReminderRulesManager />

      {/* iCalendar Subscription & Data Export */}
      <CalendarAndExportCards />

      {/* Account */}
      <Card className="p-6 space-y-5">
        <h2 className="text-base font-bold">{t("settings:account.title")}</h2>
        <div className="grid gap-4 sm:grid-cols-2">
          <div>
            <label htmlFor="acc-name" className="block text-xs font-medium text-[var(--text-muted)]">
              {t("settings:account.displayName")}
            </label>
            <div className="mt-1 flex gap-2">
              <Input id="acc-name" value={displayName} onChange={(e) => setDisplayName(e.target.value)} />
              <Button
                size="sm"
                disabled={updateProfileMutation.isPending}
                onClick={() => updateProfileMutation.mutate()}
              >
                {t("common:actions.save")}
              </Button>
            </div>
          </div>
          <div>
            <label htmlFor="acc-email" className="block text-xs font-medium text-[var(--text-muted)]">
              {t("settings:account.email")}
            </label>
            <Input id="acc-email" value={user?.email ?? ""} disabled className="mt-1" />
          </div>
        </div>

        <div className="border-t border-[var(--border-subtle)] pt-4 space-y-3">
          <h3 className="text-sm font-semibold">{t("settings:account.changePasswordTitle")}</h3>
          <div className="grid gap-3 sm:grid-cols-3">
            <Input
              type="password"
              placeholder={t("settings:account.currentPassword")}
              aria-label={t("settings:account.currentPassword")}
              value={currentPassword}
              onChange={(e) => setCurrentPassword(e.target.value)}
            />
            <Input
              type="password"
              placeholder={t("settings:account.newPassword")}
              aria-label={t("settings:account.newPassword")}
              value={newPassword}
              onChange={(e) => setNewPassword(e.target.value)}
            />
            <Button
              variant="secondary"
              disabled={changePasswordMutation.isPending || !currentPassword || !newPassword}
              onClick={() => changePasswordMutation.mutate()}
            >
              {t("settings:account.changePasswordButton")}
            </Button>
          </div>
        </div>
      </Card>

      {/* Active Sessions */}
      <Card className="p-6 space-y-4">
        <div className="flex flex-wrap items-start justify-between gap-3">
          <div>
            <h2 className="text-base font-bold">{t("settings:sessions.title")}</h2>
            <p className="text-xs text-[var(--text-muted)]">{t("settings:sessions.subtitle")}</p>
          </div>
          <Button
            variant="outline"
            size="sm"
            disabled={logoutAllMutation.isPending}
            onClick={() => logoutAllMutation.mutate()}
          >
            <LogOut className="h-4 w-4" aria-hidden="true" />
            {logoutAllMutation.isPending
              ? t("settings:sessions.loggingOutAll")
              : t("settings:sessions.logoutAll")}
          </Button>
        </div>

        {sessionsQuery.isLoading ? (
          <div className="space-y-2">
            <Skeleton className="h-16 w-full" />
            <Skeleton className="h-16 w-full" />
          </div>
        ) : sessionsQuery.isError ? (
          <ErrorBlock onRetry={() => void sessionsQuery.refetch()} />
        ) : sessionsQuery.data && sessionsQuery.data.length > 0 ? (
          <div className="space-y-2.5">
            {sessionsQuery.data.map((session) => {
              const isRevoking = revokingFamilyIds.has(session.familyId);
              return (
                <div
                  key={session.familyId}
                  className="flex flex-wrap items-center justify-between gap-3 rounded-lg border border-[var(--border-subtle)] bg-[var(--bg-secondary)] px-3.5 py-3 text-xs"
                >
                  <div className="min-w-0 flex-1 space-y-1">
                    <div className="flex flex-wrap items-center gap-2">
                      <Laptop className="h-3.5 w-3.5 shrink-0 text-[var(--text-muted)]" aria-hidden="true" />
                      <span className="font-semibold truncate max-w-md">
                        {session.userAgent || t("settings:sessions.unknownDevice")}
                      </span>
                      {session.isCurrent && (
                        <Badge variant="success">{t("settings:sessions.currentBadge")}</Badge>
                      )}
                    </div>
                    <div className="flex flex-wrap items-center gap-x-3 gap-y-1 text-[var(--text-muted)]">
                      {session.createdByIp && (
                        <span>{t("settings:sessions.ipLabel", { ip: session.createdByIp })}</span>
                      )}
                      <span>
                        {t("settings:sessions.createdLabel", {
                          date: formatInstant(session.createdAt, preferences.timeZone, lang),
                        })}
                      </span>
                      <span>
                        {t("settings:sessions.expiresLabel", {
                          date: formatInstant(session.expiresAt, preferences.timeZone, lang),
                        })}
                      </span>
                    </div>
                  </div>
                  <Button
                    variant="outline"
                    size="sm"
                    disabled={isRevoking || logoutAllMutation.isPending}
                    onClick={() =>
                      revokeSessionMutation.mutate({
                        familyId: session.familyId,
                        isCurrent: session.isCurrent,
                      })
                    }
                  >
                    {isRevoking ? t("settings:sessions.revoking") : t("settings:sessions.revoke")}
                  </Button>
                </div>
              );
            })}
          </div>
        ) : (
          <p className="text-xs text-[var(--text-muted)]">{t("settings:sessions.empty")}</p>
        )}
      </Card>

      {/* Danger Zone */}
      <Card className="border-red-500/40 p-6 space-y-4">
        <div className="flex items-start gap-2.5">
          <ShieldAlert
            className="mt-0.5 h-5 w-5 shrink-0 text-red-700 dark:text-red-400"
            aria-hidden="true"
          />
          <div>
            <h2 className="text-base font-bold text-red-700 dark:text-red-400">
              {t("settings:dangerZone.title")}
            </h2>
            <p className="text-xs text-[var(--text-muted)]">{t("settings:dangerZone.subtitle")}</p>
          </div>
        </div>

        {deleteError && (
          <div
            role="alert"
            className="rounded-lg border border-red-500/40 bg-red-500/10 p-3 text-xs text-red-700 dark:text-red-300"
          >
            {deleteError}
          </div>
        )}

        <div className="flex flex-wrap items-end gap-3">
          <div className="min-w-60 flex-1 max-w-sm">
            <label
              htmlFor="delete-account-password"
              className="block text-xs font-medium text-[var(--text-muted)]"
            >
              {t("settings:dangerZone.passwordLabel")}
            </label>
            <Input
              id="delete-account-password"
              type="password"
              autoComplete="current-password"
              placeholder={t("settings:dangerZone.passwordPlaceholder")}
              value={deletePassword}
              onChange={(e) => {
                setDeletePassword(e.target.value);
                if (deleteError) setDeleteError(null);
              }}
              className="mt-1"
            />
          </div>
          <Button
            ref={deleteTriggerRef}
            variant="destructive"
            disabled={!deletePassword || deleteAccountMutation.isPending}
            onClick={() => {
              setDeleteError(null);
              setDeleteConfirmOpen(true);
            }}
          >
            {t("settings:dangerZone.deleteButton")}
          </Button>
        </div>

        {deleteConfirmOpen && (
          <div
            role="alertdialog"
            aria-modal="true"
            aria-labelledby="delete-account-dialog-title"
            className="rounded-xl border border-red-500/50 bg-red-500/10 p-4 space-y-3"
          >
            <div className="space-y-1">
              <h3
                id="delete-account-dialog-title"
                className="text-sm font-bold text-red-700 dark:text-red-300"
              >
                {t("settings:dangerZone.confirmTitle")}
              </h3>
              <p className="text-xs text-[var(--text-muted)]">{t("settings:dangerZone.confirmBody")}</p>
            </div>
            <div className="flex flex-wrap items-center gap-2">
              <Button
                ref={deleteCancelRef}
                variant="outline"
                size="sm"
                disabled={deleteAccountMutation.isPending}
                onClick={() => {
                  setDeleteConfirmOpen(false);
                  deleteTriggerRef.current?.focus();
                }}
              >
                {t("settings:dangerZone.cancel")}
              </Button>
              <Button
                variant="destructive"
                size="sm"
                disabled={deleteAccountMutation.isPending || !deletePassword}
                onClick={() => deleteAccountMutation.mutate(deletePassword)}
              >
                {deleteAccountMutation.isPending
                  ? t("settings:dangerZone.deleting")
                  : t("settings:dangerZone.confirmButton")}
              </Button>
            </div>
          </div>
        )}
      </Card>
    </div>
  );
}

// Apply the stored theme and language before first paint to avoid a flash (not sensitive data).
(function () {
  try {
    var pref = localStorage.getItem("ea_theme") || "dark";
    var dark =
      pref === "dark" || (pref === "system" && window.matchMedia("(prefers-color-scheme: dark)").matches);
    document.documentElement.classList.toggle("dark", dark);
    document.documentElement.classList.toggle("light", !dark);
    var metaTheme = document.querySelector('meta[name="theme-color"]');
    if (metaTheme) metaTheme.setAttribute("content", dark ? "#0B0D12" : "#F8FAFC");
    var lang = localStorage.getItem("ea_lang");
    if (lang) document.documentElement.lang = lang;
  } catch (_e) {}
})();

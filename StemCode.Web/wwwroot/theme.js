// Loaded synchronously in <head> so the saved theme is applied before first paint
// (no dark flash for light-mode users). app.js calls window.applyTheme later.
(() => {
  const media = matchMedia("(prefers-color-scheme: light)");
  const stored = () => { try { return localStorage.getItem("stemcode-theme") || "system" } catch { return "system" } };
  window.applyTheme = theme => {
    const resolved = theme === "system" ? (media.matches ? "light" : "dark") : theme;
    document.documentElement.dataset.theme = resolved;
    document.querySelector('meta[name="theme-color"]')?.setAttribute("content", resolved === "light" ? "#f7f8fc" : "#080b14");
    document.getElementById("theme-toggle")?.setAttribute("data-mode", theme);
  };
  window.applyTheme(stored());
  // Follow the OS while in "system" mode.
  media.addEventListener("change", () => { if (stored() === "system") window.applyTheme("system") });
})();

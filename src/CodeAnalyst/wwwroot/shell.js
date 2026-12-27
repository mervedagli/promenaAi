// Ortak sayfa kabuğu: tema anahtarı, hesap menüsü ve giriş yapan kullanıcı. Sayfanın kendi betiğinden önce yüklenir.
// window.promenaMe: /api/me sonucu (giriş kapalıysa veya alınamazsa null); sayfalar onaylayan adı için kullanır.
(function () {
  const $ = (id) => document.getElementById(id);
  const esc = (s) => { const d = document.createElement("div"); d.textContent = s ?? ""; return d.innerHTML; };

  // Tema: "Karanlık moda geç" anahtarı. Analist seçim yapana kadar işletim sisteminin ayarı izlenir; seçim tarayıcıda
  // hatırlanır ve tüm sayfalarda geçerlidir.
  const toggle = $("darkToggle");
  if (toggle) {
    const media = window.matchMedia("(prefers-color-scheme: dark)");
    const isDark = () => document.documentElement.dataset.theme === "dark" ||
      (!document.documentElement.dataset.theme && media.matches);
    const sync = () => { toggle.checked = isDark(); };
    toggle.addEventListener("change", () => {
      const choice = toggle.checked ? "dark" : "light";
      document.documentElement.dataset.theme = choice;
      try { localStorage.setItem("kodAnalistTheme", choice); } catch { /* yalnızca bu sayfada geçerli olur */ }
    });
    media.addEventListener?.("change", sync);
    sync();
  }

  // Hesap menüsü (avatar)
  const btn = $("acctBtn"), menu = $("acctMenu");
  if (btn && menu) {
    const set = (open) => { menu.hidden = !open; btn.setAttribute("aria-expanded", String(open)); };
    btn.addEventListener("click", () => set(menu.hidden));
    document.addEventListener("click", (e) => { if (!e.target.closest(".acct")) set(false); });
    document.addEventListener("keydown", (e) => { if (e.key === "Escape" && !menu.hidden) { set(false); btn.focus(); } });
  }

  // Giriş yapan kullanıcı: avatarda baş harfler, menüde ad / e-posta ve çıkış.
  window.promenaMe = fetch("/api/me").then((r) => (r.ok ? r.json() : null)).then((me) => {
    if (!me?.authEnabled || !me.signedIn) return null;
    const initials = (me.name || me.email || "?").split(/\s+/).map((w) => w[0]).slice(0, 2).join("").toLocaleUpperCase("tr-TR");
    if ($("acctAvatar")) $("acctAvatar").textContent = initials;
    const box = $("userBox");
    if (box) {
      box.innerHTML = `<span class="grow"><strong>${esc(me.name || me.email)}</strong>` +
        (me.name && me.email ? `<small title="${esc(me.email)}">${esc(me.email)}</small>` : "") + `</span>`;
      box.hidden = false;
    }
    if ($("logoutRow")) $("logoutRow").hidden = false;
    return me;
  }).catch(() => null);

  // Aylık token hakkı: giriş yapan kullanıcı kaydedilir ve kalan hakkı avatar menüsünde görünür. Her incelemeden sonra
  // sunucu güncel durumu ("quota" olayı) gönderir; sayfalar window.promenaSetQuota ile menüyü günceller.
  const fmt = (n) => n >= 1e6 ? (n / 1e6).toLocaleString("tr-TR", { maximumFractionDigits: 1 }) + " Mn"
    : n >= 1e3 ? Math.round(n / 1e3).toLocaleString("tr-TR") + " B" : n.toLocaleString("tr-TR");
  // Hak bitti mi ve kullanıcıya gösterilecek açıklama (sayfalar "Sor" düğmelerini buna göre kapatır).
  window.promenaQuotaExhausted = () => !!window.promenaQuota && window.promenaQuota.remaining <= 0;
  window.promenaQuotaMessage = () => {
    const q = window.promenaQuota;
    if (!q) return "";
    const reset = new Date(q.resetsAt).toLocaleDateString("tr-TR", { day: "numeric", month: "long" });
    return `Bu ayki soru hakkınız doldu. Hakkınız ${reset} tarihinde yenilenir. Kayıtlı sorulardaki onaylı cevapları ` +
      "görmeye devam edebilirsiniz; ek hak için yöneticinize başvurun.";
  };
  window.promenaSetQuota = (q) => {
    window.promenaQuota = q?.enabled ? q : null;
    document.dispatchEvent(new CustomEvent("promena-quota", { detail: window.promenaQuota }));
    const row = $("quotaRow");
    if (!row) return;
    row.hidden = !window.promenaQuota;
    if (!window.promenaQuota) return;
    const pill = $("quotaPill");
    pill.innerHTML = `${esc(fmt(q.remaining))}<span class="of"> / ${esc(fmt(q.limit))}</span>`;
    pill.className = "quota-pill" + (q.remaining <= 0 ? " out" : q.remaining < q.limit * 0.1 ? " low" : "");
    const reset = new Date(q.resetsAt).toLocaleDateString("tr-TR", { day: "numeric", month: "long" });
    $("quotaReset").textContent = q.remaining <= 0 ? `Hak doldu · ${reset}'de yenilenir` : `${reset}'de yenilenir`;
    row.title = `Bu ay: ${q.used.toLocaleString("tr-TR")} / ${q.limit.toLocaleString("tr-TR")} token, ${q.questions} soru. ` +
      "Katalogdaki onaylı cevaplar hak harcamaz.";
  };
  // Soru sorma ve onay yetkisi: ekran düğmeleri buna göre açılır / kapanır (asıl kontrol sunucuda).
  // Okunamazsa açık kabul edilir; yetkisiz istek sunucudan 403 alır.
  window.promenaPerms = { canAsk: true, canApprove: true, restricted: false, isAdmin: false };
  window.promenaPermsReady = fetch("/api/permissions").then((r) => (r.ok ? r.json() : null)).then((p) => {
    if (p) window.promenaPerms = p;
    document.documentElement.classList.toggle("no-approve", window.promenaPerms.canApprove === false);
    document.documentElement.classList.toggle("no-ask", window.promenaPerms.canAsk === false);
    // Raporlar: yöneticiler ve rapor yetkisi verilenler.
    if (window.promenaPerms.canViewReports && $("reportNavLink")) $("reportNavLink").hidden = false;
    document.dispatchEvent(new CustomEvent("promena-perms", { detail: window.promenaPerms }));
    return window.promenaPerms;
  }).catch(() => window.promenaPerms);
  // Yöneticiye "Kullanıcılar" (token hakları) ve "Raporlar" bağlantıları görünür.
  fetch("/api/admin/access").then((r) => (r.ok ? r.json() : null)).then((a) => {
    if (a?.isAdmin && $("adminNavLink")) $("adminNavLink").hidden = false;
    if (a?.isAdmin && $("reportNavLink")) $("reportNavLink").hidden = false;
  }).catch(() => { });
  window.promenaQuotaReady = window.promenaMe.then(() => fetch("/api/quota"))
    .then((r) => (r.ok ? r.json() : null)).then((q) => { window.promenaSetQuota(q); return window.promenaQuota; })
    .catch(() => null);
})();

/* ==========================================================================
   凡尘模组盒子 (FanChenModManager) v1.4.2 — Desktop Frontend Application
   100% Offline Vanilla ES6, Zero External Dependencies
   ========================================================================== */

(() => {
  "use strict";

  const DEFAULT_MODELS_CATALOG = [
    { id: "gemini-3.5-flash-lite", label: "gemini-3.5-flash-lite" },
    { id: "gemini-helium", label: "gemini-helium" },
    { id: "gemini-4-hydrogen", label: "gemini-4-hydrogen" },
    { id: "gemini-4-neon", label: "gemini-4-neon" },
    { id: "gemini-4-carbon", label: "gemini-4-carbon" },
    { id: "gemini-3.8-flash", label: "gemini-3.8-flash" },
  ];

  const HEADLESS_DAEMON_PATTERNS = [
    "audiocpp_server",
    "a1asr.runtime",
    "start-audiocpp",
    "stop-audiocpp",
    "run-audiocppforgame",
  ];

  const API_ONLY_PORTS = new Set([8892, 8893]);

  const CONFLICT_CATEGORY_LABELS = {
    rules: "互斥规则",
    rule_conflict: "互斥规则",
    mutual_exclusion: "互斥模组",
    hotkey: "快捷键冲突",
    crash_rule: "高危配置",
    config_crash: "高危配置",
    baseline_security: "底座环境",
    bepinex: "底座环境",
    baseline: "底座环境",
    interop: "缓存过期",
    stray_dll: "文件规整",
    port_ai_config: "接口配置",
    port: "端口占用",
    ai_config: "AI 配置",
    network: "网络配置",
  };

  const AUTO_BACKUP_STORAGE_KEY = "fanchen_v1_auto_backup_launch";

  const state = {
    activeTab: "mods",
    activeSubtab: "profiles",
    status: null,
    ingameBridge: null,
    activeProfile: "默认方案",
    dirtyState: { is_dirty: false, pending_count: 0, reasons: [] },
    mods: [],
    conflicts: [],
    ugcOverlaps: { priority_order: [], per_npc_overrides: {}, overlaps: [] },
    profiles: [],
    backups: [],
    allConfigs: [],
    paths: null,
    aiConfig: null,
    aiLogs: [],
    bepinexLog: null,
    rules: null,

    modFilter: "all",
    modSearch: "",
    highlightModId: null,

    // Inspector Drawer State
    drawerOpen: false,
    drawerModId: null,
    drawerStandaloneCfg: null,
    drawerTab: "overview",
    readmeCache: new Map(),

    // Visual .cfg Editor State
    cfgFilesForDrawer: [],
    cfgCurrentFile: "",
    cfgDetail: null,
    cfgDraft: {},
    cfgSearch: "",
    cfgHighlightKey: null,
    cfgFocus: null,
    activeHotkeyCaptureCleanup: null,

    // Logs & Preferences
    aiLogsExpanded: false,
    aiLogTimer: null,
    autoBackupBeforeLaunch: false,

    // v2.0 Steam Workshop Browser State
    wsSort: "trend",
    wsCategory: "all",
    wsQuery: "",
    wsPage: 1,
    wsTotalPages: 1,
    wsTotalCount: 0,
    wsProxySummary: "",
    wsItems: [],
    wsLoading: false,
    wsError: "",
    wsLoadedOnce: false,
    wsDrawerOpen: false,
    wsDrawerItemId: null,
    wsDetailsCache: new Map(),

    // Modals & Drag-drop
    modalResolver: null,
    launchDirtyResolver: null,
    dragDepth: 0,

    // v1.2.0 Share Code & Interop Rebuild Notice State
    shareDecodedData: null,
    interopBannerDismissed: false,
  };

  const $ = (id) => document.getElementById(id);

  /* ========================================================================
     HTTP Helper & Core Utilities
     ======================================================================== */
  async function api(url, options = {}) {
    const fetchOpts = {
      method: options.method || "GET",
      headers: { Accept: "application/json", ...(options.headers || {}) },
    };
    if (options.rawBody !== undefined) {
      fetchOpts.body = options.rawBody;
    } else if (options.body !== undefined) {
      fetchOpts.headers["Content-Type"] = "application/json";
      fetchOpts.body = JSON.stringify(options.body);
    }
    const resp = await fetch(url, fetchOpts);
    const text = await resp.text();
    let data = {};
    if (text) {
      try {
        data = JSON.parse(text);
      } catch (_err) {
        data = { message: text };
      }
    }
    if (!resp.ok) {
      const msg = data.error || data.message || `请求失败 (${resp.status})`;
      throw new Error(msg);
    }
    return data;
  }

  function escapeHtml(str) {
    return String(str ?? "")
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;")
      .replace(/'/g, "&#39;");
  }

  function formatBytes(bytes) {
    const n = Number(bytes || 0);
    if (!Number.isFinite(n) || n <= 0) return "0 B";
    const units = ["B", "KB", "MB", "GB"];
    let idx = 0;
    let val = n;
    while (val >= 1024 && idx < units.length - 1) {
      val /= 1024;
      idx += 1;
    }
    return `${val >= 10 || idx === 0 ? val.toFixed(0) : val.toFixed(1)} ${units[idx]}`;
  }

  function showToast(message, type = "info", duration = 3400) {
    const container = $("toast-container");
    const toast = document.createElement("div");
    toast.className = `toast toast-${type}`;
    toast.innerHTML = `
      <span>${escapeHtml(message)}</span>
      <button type="button" class="toast-close" aria-label="关闭">&times;</button>
    `;
    const remove = () => {
      if (toast.parentNode) toast.parentNode.removeChild(toast);
    };
    toast.querySelector(".toast-close").addEventListener("click", remove);
    container.appendChild(toast);
    if (duration > 0) {
      window.setTimeout(remove, duration);
    }
  }

  function confirmAction({ title, message, details = [], confirmText = "确认", danger = true }) {
    return new Promise((resolve) => {
      state.modalResolver = resolve;
      $("modal-title").textContent = title;
      $("modal-message").textContent = message;

      const listEl = $("modal-details");
      if (details && details.length) {
        listEl.innerHTML = details.map((item) => `<li>${escapeHtml(item)}</li>`).join("");
        listEl.classList.remove("hidden");
      } else {
        listEl.innerHTML = "";
        listEl.classList.add("hidden");
      }

      const confirmBtn = $("modal-confirm");
      confirmBtn.textContent = confirmText;
      confirmBtn.className = danger ? "btn btn-danger" : "btn btn-primary";

      $("confirm-modal").classList.remove("hidden");
      confirmBtn.focus();
    });
  }

  function closeModal(result) {
    $("confirm-modal").classList.add("hidden");
    if (state.modalResolver) {
      const fn = state.modalResolver;
      state.modalResolver = null;
      fn(Boolean(result));
    }
  }

  function promptDirtyLaunchModal() {
    return new Promise((resolve) => {
      state.launchDirtyResolver = resolve;
      const ds = state.dirtyState || {};
      const count = Number(ds.pending_count || 0);
      $("launch-dirty-message").textContent = count > 0
        ? `有 ${count} 项模组变更尚未应用，是否立即应用并启动游戏？`
        : "存在尚未应用的模组变更，是否立即应用并启动游戏？";

      const reasons = Array.isArray(ds.reasons) ? ds.reasons : [];
      const listEl = $("launch-dirty-reasons");
      if (reasons.length) {
        listEl.innerHTML = reasons.slice(0, 6).map((r) => `<li>${escapeHtml(r)}</li>`).join("");
        listEl.classList.remove("hidden");
      } else {
        listEl.innerHTML = "";
        listEl.classList.add("hidden");
      }

      $("launch-dirty-modal").classList.remove("hidden");
      $("btn-dirty-apply-launch").focus();
    });
  }

  function closeDirtyLaunchModal(choice) {
    $("launch-dirty-modal").classList.add("hidden");
    if (state.launchDirtyResolver) {
      const fn = state.launchDirtyResolver;
      state.launchDirtyResolver = null;
      fn(choice);
    }
  }

  async function copyText(text, label = "内容") {
    try {
      if (navigator.clipboard && navigator.clipboard.writeText) {
        await navigator.clipboard.writeText(text);
      } else {
        const ta = document.createElement("textarea");
        ta.value = text;
        ta.style.position = "fixed";
        ta.style.opacity = "0";
        document.body.appendChild(ta);
        ta.select();
        document.execCommand("copy");
        document.body.removeChild(ta);
      }
      showToast(`已复制${label}`, "success", 2200);
    } catch (err) {
      showToast(`复制失败：${err.message}`, "error");
    }
  }

  /* ========================================================================
     Semantic Classification & Bespoke SVG Emblems (Zero Jargon!)
     ======================================================================== */
  const UGC_SUBTYPE_META = {
    NpcAvatar: { key: "NpcAvatar", label: "角色外观", badgeCls: "badge-teal", emblemKind: "ugc" },
    CineVideo: { key: "CineVideo", label: "过场影像", badgeCls: "badge-violet", emblemKind: "video" },
    TablePatch: { key: "TablePatch", label: "配表修改", badgeCls: "badge-amber", emblemKind: "table" },
    AssetOverride: { key: "AssetOverride", label: "资源替换", badgeCls: "badge-sky", emblemKind: "ugc" },
  };

  const NON_DEPLOYABLE_MOD_META = {
    melonloader_mod: {
      key: "melonloader_mod",
      label: "MelonLoader 专属",
      badgeCls: "badge-rose",
      emblemKind: "melon",
      slotCls: "slot-melon",
      cardCls: "is-melonloader",
      statusLabel: "底座不兼容",
      guidanceTone: "danger",
      guidanceTitle: "MelonLoader 专属插件（请勿与 BepInEx 混装）",
      defaultSummary: "MelonLoader 专属插件（与当前 BepInEx 底座不兼容，请勿混装，点击「打开目录」查看作者说明）",
      extraNote: "当前盒子基于 BepInEx 底座运行，切勿将 MelonLoader 插件强行放入 BepInEx/plugins/ 目录，以免与现有底座冲突闪退。",
    },
    manual_archive: {
      key: "manual_archive",
      label: "需手动解压",
      badgeCls: "badge-amber",
      emblemKind: "archive",
      slotCls: "slot-archive",
      cardCls: "is-manual-archive",
      statusLabel: "需手动解压",
      guidanceTone: "warning",
      guidanceTitle: "加密或特殊归档压缩包（需手动解压）",
      defaultSummary: "检测到加密压缩包或分卷归档，无法自动部署，请点击「打开目录」按作者说明手动解压后使用。",
      extraNote: "",
    },
    media_resource_pack: {
      key: "media_resource_pack",
      label: "素材资源包",
      badgeCls: "badge-sky",
      emblemKind: "media",
      slotCls: "slot-media",
      cardCls: "is-media-pack",
      statusLabel: "手动资源包",
      guidanceTone: "info",
      guidanceTitle: "素材与资源包（无需部署到插件目录）",
      defaultSummary: "音视频素材、参考音或嵌套资源包，请点击「打开目录」查看作者提供的放置与导入指引。",
      extraNote: "",
    },
    external_tool: {
      key: "external_tool",
      label: "外部工具",
      badgeCls: "badge-neutral",
      emblemKind: "tool",
      slotCls: "slot-tool",
      cardCls: "is-external-tool",
      statusLabel: "外部独立工具",
      guidanceTone: "info",
      guidanceTitle: "独立外部程序 / 脚本工具",
      defaultSummary: "独立桌面辅助程序或脚本工具，无需部署到插件目录，可点击「打开目录」或工具入口直接运行。",
      extraNote: "",
    },
  };

  function isCodeMod(mod) {
    return ["bepinex_mirror", "bepinex_zip", "bepinex_direct", "bepinex_payload"].includes(mod.mod_type);
  }

  function isUgcMod(mod) {
    return mod.mod_type === "native_ugc";
  }

  function getSpecialNonDeployableMeta(mod) {
    if (!mod) return null;
    if (NON_DEPLOYABLE_MOD_META[mod.mod_type]) {
      return NON_DEPLOYABLE_MOD_META[mod.mod_type];
    }
    if (mod.deployable === false && !isCodeMod(mod) && !isUgcMod(mod)) {
      return NON_DEPLOYABLE_MOD_META.external_tool;
    }
    return null;
  }

  function isSpecialNonDeployableMod(mod) {
    return Boolean(getSpecialNonDeployableMeta(mod));
  }

  function isToolMod(mod) {
    return isSpecialNonDeployableMod(mod);
  }

  function extractArchivePasswordHint(text) {
    const s = String(text || "");
    const m = s.match(/(?:解压)?密码\s*[:：]\s*([A-Za-z0-9_\-\u4e00-\u9fff]{1,32})/);
    return m ? m[1].trim() : "";
  }

  function getModUgcSubtypes(mod) {
    const raw = mod && Array.isArray(mod.ugc_subtypes) ? mod.ugc_subtypes : [];
    const out = [];
    for (const st of raw) {
      const key = String(st || "").trim();
      if (UGC_SUBTYPE_META[key] && !out.includes(key)) {
        out.push(key);
      }
    }
    return out;
  }

  function modAffectsSave(mod) {
    if (!mod) return false;
    return Boolean(mod.affects_save) || getModUgcSubtypes(mod).includes("TablePatch");
  }

  function getModCategoryMeta(mod) {
    if (isCodeMod(mod)) {
      return { label: "功能扩展", badgeCls: "badge-indigo", emblemKind: "code" };
    }
    const specialMeta = getSpecialNonDeployableMeta(mod);
    if (specialMeta) {
      return { label: specialMeta.label, badgeCls: specialMeta.badgeCls, emblemKind: specialMeta.emblemKind };
    }
    if (mod && mod.category_label === "辅助工具") {
      return { label: "外部工具", badgeCls: "badge-neutral", emblemKind: "tool" };
    }
    if (isUgcMod(mod)) {
      const subtypes = getModUgcSubtypes(mod);
      if (subtypes.includes("NpcAvatar")) return UGC_SUBTYPE_META.NpcAvatar;
      if (subtypes.includes("CineVideo")) return UGC_SUBTYPE_META.CineVideo;
      if (subtypes.includes("TablePatch")) return UGC_SUBTYPE_META.TablePatch;
      if (subtypes.includes("AssetOverride")) return UGC_SUBTYPE_META.AssetOverride;
      const catLabel = String(mod.category_label || "").trim();
      if (catLabel === "过场影像") return UGC_SUBTYPE_META.CineVideo;
      if (catLabel === "配表修改") return UGC_SUBTYPE_META.TablePatch;
      if (catLabel === "资源替换") return UGC_SUBTYPE_META.AssetOverride;
      return UGC_SUBTYPE_META.NpcAvatar;
    }
    if (mod && mod.category_label === "过场影像") return UGC_SUBTYPE_META.CineVideo;
    if (mod && mod.category_label === "配表修改") return UGC_SUBTYPE_META.TablePatch;
    if (mod && mod.category_label === "角色外观") return UGC_SUBTYPE_META.NpcAvatar;
    return { label: "功能扩展", badgeCls: "badge-indigo", emblemKind: "code" };
  }

  function getModExtraSubtypeMetas(mod) {
    if (!isUgcMod(mod)) return [];
    const primary = getModCategoryMeta(mod);
    const subtypes = getModUgcSubtypes(mod);
    const extras = [];
    for (const key of subtypes) {
      const meta = UGC_SUBTYPE_META[key];
      if (meta && meta.label !== primary.label) {
        extras.push(meta);
      }
    }
    return extras;
  }

  function renderModSubtypeAndSaveBadgesHtml(mod) {
    const primary = getModCategoryMeta(mod);
    const extras = getModExtraSubtypeMetas(mod);
    const parts = [`<span class="badge ${primary.badgeCls}">${escapeHtml(primary.label)}</span>`];
    for (const ex of extras) {
      parts.push(`<span class="badge ${ex.badgeCls}">${escapeHtml(ex.label)}</span>`);
    }
    if (modAffectsSave(mod)) {
      parts.push(
        `<span class="badge badge-amber badge-save-warn" title="此模组包含配表修改，可能会影响游戏存档，建议启用前先备份存档">影响存档</span>`
      );
    }
    return parts.join("");
  }

  function renderManualSlotHtml(specialMeta) {
    let iconSvg = "";
    if (specialMeta.key === "melonloader_mod") {
      iconSvg = `
        <svg viewBox="0 0 20 20" width="17" height="17" fill="none" aria-hidden="true">
          <path d="M10 3.2l7 12.6H3L10 3.2z" stroke="currentColor" stroke-width="1.7" stroke-linejoin="round" />
          <path d="M10 8v3.6m0 2.2h.01" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" />
        </svg>
      `;
    } else if (specialMeta.key === "manual_archive") {
      iconSvg = `
        <svg viewBox="0 0 20 20" width="17" height="17" fill="none" aria-hidden="true">
          <rect x="4.5" y="9" width="11" height="7.5" rx="2" stroke="currentColor" stroke-width="1.7" />
          <path d="M7 9V6.8a3 3 0 016 0V9" stroke="currentColor" stroke-width="1.7" stroke-linecap="round" />
        </svg>
      `;
    } else if (specialMeta.key === "media_resource_pack") {
      iconSvg = `
        <svg viewBox="0 0 20 20" width="17" height="17" fill="none" aria-hidden="true">
          <path d="M3.2 6.2A1.8 1.8 0 015 4.4h3.3l1.6 1.8H15a1.8 1.8 0 011.8 1.8v6.2A1.8 1.8 0 0115 16H5a1.8 1.8 0 01-1.8-1.8V6.2z" stroke="currentColor" stroke-width="1.65" stroke-linejoin="round" />
        </svg>
      `;
    } else {
      iconSvg = `
        <svg viewBox="0 0 20 20" width="17" height="17" fill="none" aria-hidden="true">
          <path d="M13.6 4.4a3.4 3.4 0 00-4.2 4.2L4.9 13.1a1.4 1.4 0 102 2l4.5-4.5a3.4 3.4 0 004.2-4.2l-2 2-1.7-.4-.4-1.7 2.1-1.9z" stroke="currentColor" stroke-width="1.55" stroke-linejoin="round" />
        </svg>
      `;
    }
    const tip = `${specialMeta.label}（不可自动部署，点击卡片查看操作指引）`;
    return `<div class="mod-manual-slot ${specialMeta.slotCls}" title="${escapeHtml(tip)}" aria-label="${escapeHtml(tip)}">${iconSvg}</div>`;
  }

  function renderCategoryEmblemSvg(emblemKind, size = 30) {
    if (emblemKind === "melon") {
      // Rose Warning Shield Motif for MelonLoader 专属
      return `
        <div class="mod-cover-emblem emblem-melon js-img-fallback">
          <svg viewBox="0 0 32 32" width="${size}" height="${size}" fill="none" aria-hidden="true">
            <path d="M16 5.5l10.5 19H5.5L16 5.5z" stroke="currentColor" stroke-width="2" stroke-linejoin="round" />
            <path d="M16 12.2v5.4m0 3.2h.01" stroke="currentColor" stroke-width="2.1" stroke-linecap="round" />
          </svg>
        </div>
      `;
    }
    if (emblemKind === "archive") {
      // Amber Locked Archive Motif for 需手动解压
      return `
        <div class="mod-cover-emblem emblem-archive js-img-fallback">
          <svg viewBox="0 0 32 32" width="${size}" height="${size}" fill="none" aria-hidden="true">
            <rect x="7" y="14" width="18" height="12" rx="3" stroke="currentColor" stroke-width="2" />
            <path d="M11 14v-3.2a5 5 0 0110 0V14" stroke="currentColor" stroke-width="2" stroke-linecap="round" />
            <circle cx="16" cy="20" r="1.6" fill="currentColor" />
          </svg>
        </div>
      `;
    }
    if (emblemKind === "media") {
      // Sky Folder/Media Motif for 素材资源包
      return `
        <div class="mod-cover-emblem emblem-media js-img-fallback">
          <svg viewBox="0 0 32 32" width="${size}" height="${size}" fill="none" aria-hidden="true">
            <path d="M5 10a3 3 0 013-3h5l2.4 2.8H24a3 3 0 013 3V22a3 3 0 01-3 3H8a3 3 0 01-3-3V10z" stroke="currentColor" stroke-width="2" stroke-linejoin="round" />
            <path d="M14 14.5l5 2.8-5 2.8v-5.6z" fill="currentColor" />
          </svg>
        </div>
      `;
    }
    if (emblemKind === "video") {
      // Violet Film Frame Motif for 过场影像
      return `
        <div class="mod-cover-emblem emblem-video js-img-fallback">
          <svg viewBox="0 0 32 32" width="${size}" height="${size}" fill="none" aria-hidden="true">
            <rect x="4.5" y="7" width="23" height="18" rx="4" stroke="currentColor" stroke-width="2" />
            <path d="M13.5 12.2l7 3.8-7 3.8v-7.6z" fill="currentColor" />
          </svg>
        </div>
      `;
    }
    if (emblemKind === "table") {
      // Amber Data Table Motif for 配表修改
      return `
        <div class="mod-cover-emblem emblem-table js-img-fallback">
          <svg viewBox="0 0 32 32" width="${size}" height="${size}" fill="none" aria-hidden="true">
            <rect x="5" y="6" width="22" height="20" rx="3.5" stroke="currentColor" stroke-width="2" />
            <path d="M5 12.5h22M5 19h22M13 12.5V26" stroke="currentColor" stroke-width="1.9" />
          </svg>
        </div>
      `;
    }
    if (emblemKind === "ugc") {
      // Celadon Scroll & Portrait Motif for 角色外观
      return `
        <div class="mod-cover-emblem emblem-ugc js-img-fallback">
          <svg viewBox="0 0 32 32" width="${size}" height="${size}" fill="none" aria-hidden="true">
            <rect x="6" y="5" width="20" height="22" rx="4" stroke="currentColor" stroke-width="2" />
            <circle cx="16" cy="13" r="3.4" stroke="currentColor" stroke-width="1.9" />
            <path d="M10.4 22.5c1-2.6 3.1-4.1 5.6-4.1s4.6 1.5 5.6 4.1" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" />
          </svg>
        </div>
      `;
    }
    if (emblemKind === "tool") {
      // Slate Wrench Motif for 辅助工具
      return `
        <div class="mod-cover-emblem emblem-tool js-img-fallback">
          <svg viewBox="0 0 32 32" width="${size}" height="${size}" fill="none" aria-hidden="true">
            <path d="M21.8 6.5a5.5 5.5 0 00-6.8 6.8l-7.2 7.2a2.2 2.2 0 103.1 3.1l7.2-7.2a5.5 5.5 0 006.8-6.8l-3.2 3.2-2.8-.7-.7-2.8 3.6-2.8z" stroke="currentColor" stroke-width="1.9" stroke-linejoin="round" />
          </svg>
        </div>
      `;
    }
    // Indigo Isometric Cube Motif for 功能扩展
    return `
      <div class="mod-cover-emblem emblem-code js-img-fallback">
        <svg viewBox="0 0 32 32" width="${size}" height="${size}" fill="none" aria-hidden="true">
          <path d="M16 5.5L25.5 10.8v10.4L16 26.5 6.5 21.2V10.8L16 5.5z" stroke="currentColor" stroke-width="2" stroke-linejoin="round" />
          <path d="M6.8 11l9.2 5.2 9.2-5.2M16 16.2v10.1" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round" />
        </svg>
      </div>
    `;
  }

  function normalizeMediaOrThumbUrl(rawUrl) {
    const s = String(rawUrl || "").trim();
    if (!s) return "";
    if (/^https?:\/\//i.test(s)) {
      return `/api/workshop/thumb?url=${encodeURIComponent(s)}`;
    }
    return s;
  }

  function renderModCoverHtml(mod, iconSize = 30) {
    const meta = getModCategoryMeta(mod);
    const fallbackHtml = renderCategoryEmblemSvg(meta.emblemKind, iconSize);
    if (mod && Object.prototype.hasOwnProperty.call(mod, "cover_url") && !mod.cover_url) {
      return fallbackHtml;
    }
    const rawCover = (mod && mod.cover_url) || `/api/media?scope=mod_cover&mod_id=${encodeURIComponent(mod.id)}`;
    const coverUrl = normalizeMediaOrThumbUrl(rawCover);
    if (!coverUrl) {
      return fallbackHtml;
    }
    return `
      <img class="mod-cover-img" src="${escapeHtml(coverUrl)}" alt="" loading="lazy" />
      ${fallbackHtml.replace('class="mod-cover-emblem', 'class="mod-cover-emblem hidden')}
    `;
  }

  function renderNpcPortraitHtml(portraitUrl) {
    const fallback = `
      <div class="npc-portrait-fallback js-img-fallback ${portraitUrl ? "hidden" : ""}">
        <svg viewBox="0 0 36 36" width="34" height="34" fill="none" aria-hidden="true">
          <circle cx="18" cy="14" r="5" stroke="currentColor" stroke-width="2" />
          <path d="M9.5 28c1.6-4.2 4.8-6.6 8.5-6.6s6.9 2.4 8.5 6.6" stroke="currentColor" stroke-width="2" stroke-linecap="round" />
        </svg>
      </div>
    `;
    if (!portraitUrl) return fallback;
    return `
      <img class="npc-portrait-img" src="${escapeHtml(portraitUrl)}" alt="" loading="lazy" />
      ${fallback}
    `;
  }

  function formatCleanModSummary(mod) {
    const npcs = Array.isArray(mod.npc_items) ? mod.npc_items : [];
    let raw = String(mod.summary || "").trim();
    // Strip any accidental technical spaces/10005/npc_100000 paths from primary UI
    raw = raw.replace(/spaces\/\d+\/npc_[a-zA-Z0-9_]+/gi, "").replace(/\s{2,}/g, " ").trim();

    if (!raw && npcs.length > 0) {
      const names = [];
      for (const item of npcs) {
        const nm = String(item.display_name || item.name || "").trim();
        if (nm && !names.includes(nm) && !nm.startsWith("npc_")) {
          names.push(nm);
        }
        if (names.length >= 3) break;
      }
      raw = names.length
        ? `包含 ${names.join("、")} 等 ${npcs.length} 位角色外观`
        : `包含 ${npcs.length} 位角色外观`;
    }

    if (!raw) {
      const specialMeta = getSpecialNonDeployableMeta(mod);
      if (specialMeta) {
        raw = specialMeta.defaultSummary;
      } else if (isUgcMod(mod)) {
        const catLabel = getModCategoryMeta(mod).label;
        if (catLabel === "过场影像") raw = "过场影像与剧情演出扩展";
        else if (catLabel === "配表修改") raw = "游戏数据与配表修改扩展";
        else if (catLabel === "资源替换") raw = "游戏美术与界面资源替换";
        else raw = "角色动态立绘与外观包";
      } else {
        raw = "游戏功能与体验扩展";
      }
    }

    const parts = [raw];
    if (mod.size_bytes > 0) {
      parts.push(formatBytes(mod.size_bytes));
    }
    return parts.join(" · ");
  }

  function filterSafeCompanionActions(mod) {
    const rawList = Array.isArray(mod.companion_actions) ? mod.companion_actions : [];
    return rawList.filter((act) => {
      if (!act || typeof act !== "object") return false;
      const targetLower = String(act.target || act.path || act.url || act.label || "").toLowerCase();
      if (HEADLESS_DAEMON_PATTERNS.some((pat) => targetLower.includes(pat))) {
        return false;
      }
      if (act.kind === "open_url" && act.port && API_ONLY_PORTS.has(Number(act.port))) {
        return false;
      }
      return true;
    });
  }

  function isOverlapConflict(item) {
    const cat = String(item.category || item.dimension || item.type || "").toLowerCase();
    const sev = String(item.severity || "").toLowerCase();
    return cat === "ugc_overlap" || cat === "ugc" || sev === "overlap";
  }

  function normalizeSeverity(sev) {
    const s = String(sev || "info").toLowerCase();
    if (["error", "critical", "fatal", "high", "严重"].includes(s)) return "error";
    if (["warning", "warn", "medium", "警告"].includes(s)) return "warning";
    return "info";
  }

  function getRealIssues() {
    return (state.conflicts || []).filter((c) => !isOverlapConflict(c));
  }

  function getActiveOverlaps() {
    const list = (state.ugcOverlaps && Array.isArray(state.ugcOverlaps.overlaps))
      ? state.ugcOverlaps.overlaps
      : [];
    return list.filter((ov) => Array.isArray(ov.candidates) && ov.candidates.length >= 2);
  }

  function findModByKey(key) {
    const k = String(key || "").toLowerCase();
    if (!k) return null;
    return state.mods.find(
      (m) =>
        String(m.id || "").toLowerCase() === k ||
        String(m.workshop_id || "").toLowerCase() === k ||
        String(m.name || "").toLowerCase() === k
    ) || null;
  }

  function getModRealIssues(mod) {
    const modKeys = new Set(
      [mod.id, mod.workshop_id, mod.name]
        .filter(Boolean)
        .map((v) => String(v).toLowerCase())
    );
    return getRealIssues().filter((c) => {
      const involved = c.mod_ids || c.mods || c.affected_mods || [];
      return involved.some((id) => modKeys.has(String(id).toLowerCase()));
    });
  }

  function getModOverlapCharCount(mod) {
    const overlaps = getActiveOverlaps();
    let count = 0;
    for (const ov of overlaps) {
      if ((ov.candidates || []).some((c) => String(c.mod_id) === String(mod.id))) {
        count += 1;
      }
    }
    return count;
  }

  function syncDirtyAndProfileFromPayload(data) {
    if (!data || typeof data !== "object") return;
    if (typeof data.active_profile === "string" && data.active_profile.trim()) {
      state.activeProfile = data.active_profile.trim();
    }
    if (data.dirty_state && typeof data.dirty_state === "object") {
      state.dirtyState = {
        is_dirty: Boolean(data.dirty_state.is_dirty),
        pending_count: Number(data.dirty_state.pending_count || 0),
        reasons: Array.isArray(data.dirty_state.reasons) ? data.dirty_state.reasons : [],
      };
    } else if (Array.isArray(data.mods)) {
      const dirtyMods = data.mods.filter((m) => Boolean(m.dirty) || (isCodeMod(m) && Boolean(m.enabled) !== Boolean(m.deployed)));
      state.dirtyState = {
        is_dirty: dirtyMods.length > 0,
        pending_count: dirtyMods.length,
        reasons: dirtyMods.map((m) => `${m.name || m.id} 状态待同步`),
      };
    }
  }

  /* ========================================================================
     API Data Loaders
     ======================================================================== */
  async function loadStatus() {
    const data = await api("/api/status");
    state.status = data;
    if (data && data.ingame_bridge && typeof data.ingame_bridge === "object") {
      state.ingameBridge = { ...(state.ingameBridge || {}), ...data.ingame_bridge };
    }
    syncDirtyAndProfileFromPayload(data);
    renderHeaderStatus();
    renderIngameBridge();
  }

  async function loadIngameStatus() {
    try {
      const data = await api("/api/ingame/status");
      if (data && typeof data === "object") {
        state.ingameBridge = data;
      }
    } catch (_err) {
      // Fallback to status.ingame_bridge or status.game fields
    }
    renderHeaderStatus();
    renderIngameBridge();
  }

  async function loadMods() {
    const data = await api("/api/mods");
    state.mods = Array.isArray(data.mods) ? data.mods : [];
    if (Array.isArray(data.conflicts)) {
      state.conflicts = data.conflicts;
    }
    if (Array.isArray(data.profiles)) {
      state.profiles = data.profiles;
    }
    syncDirtyAndProfileFromPayload(data);
    renderHeaderStatus();
    renderMods();
    renderConflictsAndOverlaps();
    renderProfiles();
    updateNavBadges();
    if (state.drawerOpen && state.drawerModId) {
      refreshOpenDrawerHeader();
    }
  }

  function applyUgcOverlapsResponse(data) {
    if (!data || typeof data !== "object" || Array.isArray(data)) return false;
    let src = data;
    if (data.ugc_overlaps && typeof data.ugc_overlaps === "object" && !Array.isArray(data.ugc_overlaps)) {
      src = data.ugc_overlaps;
    } else if (data.overlaps && typeof data.overlaps === "object" && !Array.isArray(data.overlaps) && Array.isArray(data.overlaps.overlaps)) {
      src = data.overlaps;
    }
    if (!Array.isArray(src.overlaps)) return false;

    state.ugcOverlaps = {
      priority_order: Array.isArray(src.priority_order)
        ? src.priority_order
        : (Array.isArray(data.priority_order) ? data.priority_order : (state.ugcOverlaps.priority_order || [])),
      per_npc_overrides: (src.per_npc_overrides && typeof src.per_npc_overrides === "object" && !Array.isArray(src.per_npc_overrides))
        ? src.per_npc_overrides
        : ((data.per_npc_overrides && typeof data.per_npc_overrides === "object" && !Array.isArray(data.per_npc_overrides))
          ? data.per_npc_overrides
          : (state.ugcOverlaps.per_npc_overrides || {})),
      overlaps: src.overlaps,
    };
    return true;
  }

  async function loadUgcOverlaps() {
    try {
      const data = await api("/api/ugc/overlaps");
      applyUgcOverlapsResponse(data);
    } catch (_err) {
      // Graceful fallback if endpoint returns empty or before first scan
    }
    renderMods();
    renderConflictsAndOverlaps();
    updateNavBadges();
    if (state.drawerOpen && state.drawerTab === "npcs" && state.drawerModId) {
      const mod = findModByKey(state.drawerModId);
      if (mod) renderDrawerNpcsTab(mod);
    }
  }

  async function loadConflicts() {
    const [confData] = await Promise.all([
      api("/api/conflicts"),
      loadUgcOverlaps(),
    ]);
    state.conflicts = Array.isArray(confData.conflicts)
      ? confData.conflicts
      : (Array.isArray(confData) ? confData : []);
    renderConflictsAndOverlaps();
    renderMods();
    updateNavBadges();
  }

  async function loadProfiles() {
    const data = await api("/api/profiles");
    state.profiles = Array.isArray(data.profiles) ? data.profiles : (Array.isArray(data) ? data : []);
    if (typeof data.active_profile === "string" && data.active_profile.trim()) {
      state.activeProfile = data.active_profile.trim();
    }
    renderProfiles();
    renderHeaderStatus();
    updateNavBadges();
  }

  async function loadBackups() {
    try {
      const data = await api("/api/backups");
      state.backups = Array.isArray(data.backups) ? data.backups : (Array.isArray(data) ? data : []);
      if (typeof data.auto_backup_on_launch === "boolean") {
        state.autoBackupBeforeLaunch = data.auto_backup_on_launch;
        $("chk-auto-backup-launch").checked = state.autoBackupBeforeLaunch;
      }
    } catch (_err) {
      state.backups = [];
    }
    renderBackups();
    updateNavBadges();
  }

  async function loadAllConfigs() {
    try {
      const data = await api("/api/configs");
      state.allConfigs = Array.isArray(data.files) ? data.files : (Array.isArray(data) ? data : []);
    } catch (_err) {
      state.allConfigs = [];
    }
    renderAllConfigsBrowser();
    renderIngameBridge();
  }

  async function loadPaths() {
    const data = await api("/api/paths");
    state.paths = data;
    renderPaths();
  }

  async function loadAiConfig() {
    const data = await api("/api/ai/config");
    state.aiConfig = data;
    renderAiConfig();
  }

  async function loadAiLogs(silent = false) {
    try {
      const data = await api("/api/ai/logs");
      state.aiLogs = Array.isArray(data.logs) ? data.logs : [];
      renderAiLogs();
    } catch (err) {
      if (!silent) showToast(`读取日志失败：${err.message}`, "error");
    }
  }

  async function loadBepinexLog() {
    const data = await api("/api/logs/bepinex");
    state.bepinexLog = data;
    renderBepinexLog();
  }

  async function loadRules() {
    const data = await api("/api/rules");
    state.rules = data;
    renderRules();
  }

  async function refreshAll(showFeedback = false) {
    try {
      await Promise.all([
        loadStatus(),
        loadIngameStatus(),
        loadMods(),
        loadUgcOverlaps(),
        loadBackups(),
        loadAllConfigs(),
        loadPaths(),
        loadAiConfig(),
        loadAiLogs(true),
        loadRules(),
      ]);
      if (state.activeTab === "advanced" && state.activeSubtab === "env") {
        await Promise.all([
          loadBepinexLog().catch(() => {}),
          loadAllConfigs().catch(() => {}),
        ]);
      }
      if (showFeedback) {
        showToast("已刷新全部状态", "success", 2000);
      }
    } catch (err) {
      showToast(`加载失败：${err.message}`, "error");
    }
  }

  /* ========================================================================
     Topbar, Hero Strip & Navigation Badges
     ======================================================================== */
  function renderHeaderStatus() {
    const st = state.status || {};
    const game = st.game || {};
    const gw = st.gateway || {};

    const ver = st.version || "1.4.2";
    $("app-version").textContent = String(ver).startsWith("v") ? String(ver) : `v${ver}`;

    // v1.2.0 Non-Blocking Interop Cache Rebuild Reassurance Banner
    const interopPending = Boolean(st.interop_rebuild_pending || game.interop_rebuild_pending);
    if (interopPending && !state.interopBannerDismissed) {
      showInteropRebuildBanner(st.interop_stale_message || game.interop_stale_message || "");
    } else if (!interopPending) {
      state.interopBannerDismissed = false;
      $("interop-rebuild-banner").classList.add("hidden");
    }

    // Header Profile Switcher
    $("top-profile-name").textContent = state.activeProfile || "默认方案";
    renderTopProfileDropdown();

    // Environment Status Pills
    const gameDot = $("dot-top-game");
    const gameText = $("top-game-text");
    if (game.game_found) {
      gameDot.className = "status-dot dot-ok";
      gameText.textContent = "游戏已就绪";
    } else {
      gameDot.className = "status-dot dot-error";
      gameText.textContent = "未定位游戏";
    }

    const gwRunning = Boolean(gw.running || gw.is_running);
    $("dot-top-gw").className = `status-dot ${gwRunning ? "dot-ok" : "dot-neutral"}`;
    $("top-gw-text").textContent = gwRunning ? "AI 网关运行中" : "AI 网关未启动";
    $("dot-ai-nav").className = `status-dot ${gwRunning ? "dot-ok" : "dot-neutral"}`;

    // Topbar In-Game Title-Screen Bridge Pill
    const ig = resolveIngameBridgeInfo();
    const igDot = $("dot-top-ingame");
    const igText = $("top-ingame-text");
    const igBtn = $("status-ingame-btn");
    if (ig.enabled && ig.installed) {
      igDot.className = "status-dot dot-ok";
      igText.textContent = "游戏内面板已就绪";
      igBtn.title = `${ig.entryMode}（点击管理游戏内面板）`;
    } else if (ig.enabled && !ig.installed) {
      igDot.className = "status-dot dot-warn";
      igText.textContent = "游戏内面板待安装";
      igBtn.title = "点击顶部「应用变更」即可部署游戏内标题页面板";
    } else if (!ig.enabled && ig.installed) {
      igDot.className = "status-dot dot-warn";
      igText.textContent = "游戏内面板待移除";
      igBtn.title = "点击顶部「应用变更」即可移除游戏内标题页面板";
    } else {
      igDot.className = "status-dot dot-neutral";
      igText.textContent = "游戏内面板未启用";
      igBtn.title = "点击前往「环境与日志」开启游戏内标题页面板";
    }

    // Smart Dirty-State Deploy Button
    const ds = state.dirtyState || { is_dirty: false, pending_count: 0, reasons: [] };
    const deployBtn = $("btn-top-deploy");
    const deployDot = $("top-deploy-dot");
    const deployIcon = $("top-deploy-icon");
    const deployLabel = $("top-deploy-label");

    if (ds.is_dirty) {
      deployBtn.className = "btn btn-deploy-dirty";
      deployDot.classList.remove("hidden");
      deployIcon.innerHTML = `<path d="M10 3.5v9.5m0 0l-3.5-3.5M10 13l3.5-3.5M4.5 16.2h11" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" />`;
      const countSuffix = ds.pending_count > 0 ? ` (${ds.pending_count})` : "";
      deployLabel.textContent = `应用变更${countSuffix}`;
      deployBtn.title = (ds.reasons && ds.reasons.length)
        ? ds.reasons.join("；")
        : "将待生效的模组与角色外观变更写入游戏目录";
    } else {
      deployBtn.className = "btn btn-deploy-clean";
      deployDot.classList.add("hidden");
      deployIcon.innerHTML = `<path d="M5 10.5l3.3 3.3L15.2 7" stroke="currentColor" stroke-width="2" stroke-linecap="round" stroke-linejoin="round" />`;
      deployLabel.textContent = "已同步";
      deployBtn.title = "全部模组与角色外观均已同步（点击可重新校验写入）";
    }

    // Advanced -> Environment Diagnostics
    $("env-game-status").textContent = game.game_found ? "已就绪" : "未找到";
    $("env-unity-version").textContent = game.unity_version || (game.game_found ? "IL2CPP" : "—");
    $("env-bepinex-status").textContent = game.bepinex_installed
      ? (game.bepinex_version ? String(game.bepinex_version).replace(/^BepInEx\s*/i, "") : "已安装")
      : "未安装";
    $("diag-doorstop-status").textContent = game.bepinex_installed
      ? (game.doorstop_enabled === false ? "已关闭" : "已启用")
      : "未安装";
    $("diag-interop-status").textContent = game.interop_stale
      ? "缓存已过期"
      : (game.interop_exists ? "正常" : "首次启动自动生成");
    $("diag-assembly-hash").textContent = game.game_assembly_hash
      ? String(game.game_assembly_hash).slice(0, 18)
      : "—";

    const interopBadge = $("diag-interop-badge");
    if (game.interop_stale) {
      interopBadge.className = "badge badge-amber";
      interopBadge.textContent = "需清理";
    } else if (game.interop_exists) {
      interopBadge.className = "badge badge-emerald";
      interopBadge.textContent = "正常";
    } else {
      interopBadge.className = "badge badge-neutral";
      interopBadge.textContent = "待生成";
    }
  }

  function resolveIngameBridgeInfo() {
    const st = state.status || {};
    const game = st.game || {};
    const raw = state.ingameBridge || st.ingame_bridge || {};
    const enabled = raw.enabled !== undefined
      ? Boolean(raw.enabled)
      : (game.ingame_bridge_enabled !== undefined ? Boolean(game.ingame_bridge_enabled) : true);
    const installed = raw.installed !== undefined
      ? Boolean(raw.installed)
      : Boolean(game.ingame_bridge_installed);
    const prebuiltReady = raw.prebuilt_ready !== undefined
      ? Boolean(raw.prebuilt_ready)
      : (game.ingame_bridge_prebuilt_ready !== undefined ? Boolean(game.ingame_bridge_prebuilt_ready) : true);
    const hotkey = String(raw.hotkey || "F9").trim() || "F9";
    const entryMode = String(raw.entry_mode || `标题页「模组盒子」按钮 · 快捷键 ${hotkey}`).trim();
    const cfgFile = String(raw.cfg_file || "com.fanchen.modmanager.ingame.cfg").trim();
    const cfgExists = Boolean(raw.cfg_exists);
    return { enabled, installed, prebuiltReady, hotkey, entryMode, cfgFile, cfgExists };
  }

  function renderIngameBridge() {
    const ig = resolveIngameBridgeInfo();
    $("ingame-ui-toggle").checked = ig.enabled;

    const statusBadge = $("ingame-status-badge");
    if (ig.enabled && ig.installed) {
      statusBadge.className = "badge badge-emerald";
      statusBadge.textContent = "已部署";
    } else if (ig.enabled && !ig.installed) {
      statusBadge.className = "badge badge-amber";
      statusBadge.textContent = "待下次应用安装";
    } else if (!ig.enabled && ig.installed) {
      statusBadge.className = "badge badge-amber";
      statusBadge.textContent = "待下次应用移除";
    } else {
      statusBadge.className = "badge badge-neutral";
      statusBadge.textContent = "未启用";
    }

    const prebuiltBadge = $("ingame-prebuilt-badge");
    if (ig.prebuiltReady) {
      prebuiltBadge.className = "badge badge-indigo";
      prebuiltBadge.textContent = `快捷键 ${ig.hotkey}`;
    } else {
      prebuiltBadge.className = "badge badge-neutral";
      prebuiltBadge.textContent = "组件待就绪";
    }

    $("ingame-entry-text").textContent = ig.entryMode;

    const ingameCfgLow = ig.cfgFile.toLowerCase();
    const hasIngameCfg = ig.cfgExists || (state.allConfigs || []).some((item) => {
      const fname = typeof item === "string" ? item : (item.file || item.filename || item.name || "");
      return String(fname).toLowerCase() === ingameCfgLow;
    });
    $("btn-edit-ingame-cfg").classList.toggle("hidden", !hasIngameCfg);
    $("ingame-cfg-hint").classList.toggle("hidden", hasIngameCfg);
  }

  function renderTopProfileDropdown() {
    const listEl = $("top-profile-list");
    const profiles = state.profiles || [];
    if (!profiles.length) {
      listEl.innerHTML = `<div class="empty-state-compact">暂无已保存方案</div>`;
      return;
    }

    listEl.innerHTML = profiles
      .map((p) => {
        const name = p.name || p.id || "默认方案";
        const isActive = name === state.activeProfile || Boolean(p.active);
        const modIds = p.enabled_ids || p.enabled_mods || p.mods || [];
        const modCount = Array.isArray(modIds) ? modIds.length : Number(p.mod_count || 0);
        return `
          <button type="button" class="profile-dropdown-item ${isActive ? "is-active" : ""}" data-quick-profile="${escapeHtml(name)}">
            <span>${isActive ? "✓ " : ""}${escapeHtml(name)}</span>
            <span class="profile-dd-meta">${modCount} 项</span>
          </button>
        `;
      })
      .join("");
  }

  function updateNavBadges() {
    const total = state.mods.length;
    const enabled = state.mods.filter((m) => m.enabled && !isSpecialNonDeployableMod(m)).length;
    $("badge-mods").textContent = `${enabled}/${total}`;

    // Hero Overview 3 Cards
    $("hero-val-enabled").textContent = String(enabled);
    $("hero-sub-enabled").textContent = `/ ${total} 个模组`;

    const activeOverlaps = getActiveOverlaps();
    const overlapCharCount = activeOverlaps.length;
    $("hero-val-overlaps").textContent = String(overlapCharCount);
    $("hero-sub-overlaps").textContent = overlapCharCount > 0 ? "位角色可挑选外观" : "无外观重叠";
    $("hero-well-overlaps").className = `hero-icon-well ${overlapCharCount > 0 ? "well-amber" : "well-teal"}`;

    const realIssues = getRealIssues();
    const errCount = realIssues.filter((c) => normalizeSeverity(c.severity) === "error").length;
    $("hero-val-issues").textContent = String(realIssues.length);
    $("hero-sub-issues").textContent = realIssues.length > 0 ? "点击一键自动修复" : "运行环境健康";
    $("hero-well-issues").className = `hero-icon-well ${realIssues.length > 0 ? "well-rose" : "well-emerald"}`;

    // Sidebar Diagnostic Badge: red/amber ONLY for real issues; soft teal for character overlaps
    const confBadge = $("badge-conflicts");
    confBadge.className = "nav-count";
    if (realIssues.length > 0) {
      confBadge.textContent = String(realIssues.length);
      confBadge.classList.add(errCount > 0 ? "count-danger" : "count-warn");
    } else if (overlapCharCount > 0) {
      confBadge.textContent = `覆盖 ${overlapCharCount}`;
      confBadge.classList.add("count-teal");
    } else {
      confBadge.classList.add("hidden");
    }

    $("badge-backups").textContent = String(state.backups.length);
    $("badge-profiles").textContent = String(state.profiles.length);
  }

  /* ========================================================================
     Section 1: Rich 2-Line Mod Cards Renderer
     ======================================================================== */
  function renderMods() {
    const mods = state.mods || [];
    const codeCount = mods.filter(isCodeMod).length;
    const ugcCount = mods.filter(isUgcMod).length;
    const toolCount = mods.filter(isToolMod).length;
    const overlapModsCount = mods.filter((m) => getModOverlapCharCount(m) > 0).length;

    $("count-all").textContent = String(mods.length);
    $("count-bepinex").textContent = String(codeCount);
    $("count-ugc").textContent = String(ugcCount);
    $("count-tool").textContent = String(toolCount);
    $("count-overlap").textContent = String(overlapModsCount);

    const query = state.modSearch.trim().toLowerCase();
    const filtered = mods.filter((mod) => {
      if (state.modFilter === "code" && !isCodeMod(mod)) return false;
      if (state.modFilter === "ugc" && !isUgcMod(mod)) return false;
      if (state.modFilter === "tool" && !isToolMod(mod)) return false;
      if (state.modFilter === "overlaps" && getModOverlapCharCount(mod) === 0) return false;

      if (!query) return true;
      const npcNames = (mod.npc_items || []).map((n) => [n.display_name, n.name, n.title, n.subtitle].filter(Boolean).join(" "));
      const extraSubtypeLabels = getModExtraSubtypeMetas(mod).map((m) => m.label);
      const specialMeta = getSpecialNonDeployableMeta(mod);
      const haystack = [
        mod.name,
        mod.summary,
        mod.author,
        getModCategoryMeta(mod).label,
        specialMeta ? `辅助工具 ${specialMeta.statusLabel} ${specialMeta.label}` : "",
        ...extraSubtypeLabels,
        modAffectsSave(mod) ? "影响存档 配表修改" : "",
        ...npcNames,
      ]
        .filter(Boolean)
        .join(" ")
        .toLowerCase();
      return haystack.includes(query);
    });

    const container = $("mod-list");
    if (!filtered.length) {
      container.innerHTML = `<div class="empty-state">${
        mods.length === 0
          ? "未发现已安装模组。可直接拖入本地 .zip，或将网盘/群内下载的 .zip 放入外部模组目录后点击「刷新」自动纳管。"
          : "没有找到匹配的模组或角色姓名。"
      }</div>`;
      return;
    }

    container.innerHTML = filtered
      .map((mod) => {
        const specialMeta = getSpecialNonDeployableMeta(mod);
        const isNonDeployable = Boolean(specialMeta);
        const subtypeBadgesHtml = renderModSubtypeAndSaveBadgesHtml(mod);
        const summaryLine = formatCleanModSummary(mod);
        const realIssues = getModRealIssues(mod);
        const overlapCount = getModOverlapCharCount(mod);
        const hasCfg = Array.isArray(mod.cfg_files) && mod.cfg_files.length > 0;
        const isSelected = state.drawerOpen && state.drawerModId === mod.id;
        const isHighlighted = state.highlightModId === mod.id;

        // Primary quick companion button on card (e.g. :8848 Web Console or GUI tool)
        const safeActions = filterSafeCompanionActions(mod);
        const primaryCompanions = safeActions.filter((a) => a.kind === "open_url" || a.kind === "open_exe").slice(0, 2);
        const companionBtnsHtml = primaryCompanions
          .map(
            (act, idx) => `
              <button type="button" class="pill-btn mod-companion-btn"
                data-mod-id="${escapeHtml(mod.id)}"
                data-act-kind="${escapeHtml(act.kind)}"
                data-act-target="${escapeHtml(act.target || act.path || "")}"
                data-act-url="${escapeHtml(act.url || "")}"
                data-act-idx="${idx}">
                <span>${escapeHtml(act.label || "打开工具")}</span>
              </button>
            `
          )
          .join("");

        const manualFolderBtnHtml = isNonDeployable && mod.source_path
          ? `<button type="button" class="pill-btn mod-companion-btn"
               data-mod-id="${escapeHtml(mod.id)}"
               data-act-kind="open_folder"
               data-act-target="${escapeHtml(mod.source_path)}"
               data-act-url="">
               <span>打开目录</span>
             </button>`
          : "";

        const cfgBtnHtml = hasCfg
          ? `<button type="button" class="pill-btn mod-open-cfg-btn" data-mod-id="${escapeHtml(mod.id)}">
               <span>⚙ 参数配置</span>
             </button>`
          : "";

        const issuePillHtml = realIssues.length > 0
          ? `<button type="button" class="pill-btn pill-btn-issue mod-jump-issues-btn" data-mod-id="${escapeHtml(mod.id)}">
               <span>待处理 ${realIssues.length}</span>
             </button>`
          : "";

        const overlapPillHtml = overlapCount > 0
          ? `<button type="button" class="pill-btn pill-btn-overlap mod-jump-overlaps-btn" data-mod-id="${escapeHtml(mod.id)}">
               <span>覆盖 ${overlapCount} 人</span>
             </button>`
          : "";

        const localBadgeHtml = mod.source === "local"
          ? `<span class="badge badge-neutral">本地导入</span>`
          : "";

        const dirtyBadgeHtml = !isNonDeployable && mod.dirty
          ? `<span class="badge badge-amber">待同步</span>`
          : "";

        const leftControlHtml = isNonDeployable
          ? renderManualSlotHtml(specialMeta)
          : `<label class="switch switch-lg mod-switch-wrap" title="${mod.enabled ? "停用此模组" : "启用此模组"}">
               <input type="checkbox" class="mod-toggle-input" data-mod-id="${escapeHtml(mod.id)}" ${mod.enabled ? "checked" : ""} />
               <span class="switch-slider"></span>
             </label>`;

        const cardStateCls = isNonDeployable
          ? `is-manual-only ${specialMeta.cardCls}`
          : (mod.enabled ? "is-enabled" : "is-disabled");

        return `
          <article class="mod-card ${cardStateCls} ${isSelected ? "is-selected" : ""} ${isHighlighted ? "mod-highlight" : ""}"
            data-mod-id="${escapeHtml(mod.id)}">
            <div class="mod-card-left">
              ${leftControlHtml}

              <div class="mod-cover-box">
                ${renderModCoverHtml(mod, 30)}
              </div>

              <div class="mod-info-col">
                <div class="mod-title-row">
                  <span class="mod-name">${escapeHtml(mod.name || mod.id)}</span>
                  ${subtypeBadgesHtml}
                  ${localBadgeHtml}
                  ${dirtyBadgeHtml}
                </div>
                <p class="mod-summary-line">${escapeHtml(summaryLine)}</p>
              </div>
            </div>

            <div class="mod-card-right">
              ${issuePillHtml}
              ${overlapPillHtml}
              ${companionBtnsHtml}
              ${manualFolderBtnHtml}
              ${cfgBtnHtml}
              <button type="button" class="mod-chevron-btn mod-open-drawer-btn" data-mod-id="${escapeHtml(mod.id)}" aria-label="打开详情检视器">
                <svg viewBox="0 0 18 18" width="18" height="18" fill="none" aria-hidden="true">
                  <path d="M6.8 4.5L11.3 9l-4.5 4.5" stroke="currentColor" stroke-width="1.9" stroke-linecap="round" stroke-linejoin="round" />
                </svg>
              </button>
            </div>
          </article>
        `;
      })
      .join("");
  }

  /* ========================================================================
     Right Slide-Over Inspector Drawer (Overview / Gale .cfg / Characters)
     ======================================================================== */
  function cleanupHotkeyListener() {
    if (typeof state.activeHotkeyCaptureCleanup === "function") {
      state.activeHotkeyCaptureCleanup();
      state.activeHotkeyCaptureCleanup = null;
    }
  }

  function normalizeCfgFocus(focusOrKey) {
    if (!focusOrKey) return null;
    if (typeof focusOrKey === "string") {
      const k = focusOrKey.trim();
      return k ? { file: "", section: "", key: k, hotkey: k, focusedOnly: true } : null;
    }
    if (typeof focusOrKey === "object") {
      return {
        file: String(focusOrKey.file || focusOrKey.cfg_file || "").trim(),
        section: String(focusOrKey.section || focusOrKey.cfg_section || "").trim(),
        key: String(focusOrKey.key || focusOrKey.cfg_key || "").trim(),
        hotkey: String(focusOrKey.hotkey || "").trim(),
        focusedOnly: focusOrKey.focusedOnly !== false,
      };
    }
    return null;
  }

  function closeDrawer() {
    cleanupHotkeyListener();
    state.drawerOpen = false;
    state.drawerModId = null;
    state.drawerStandaloneCfg = null;
    state.cfgFocus = null;
    state.cfgHighlightKey = null;
    $("inspector-drawer").classList.add("hidden");
    $("inspector-backdrop").classList.add("hidden");
    renderMods();
  }

  function openModDrawer(modId, preferredTab = "overview", highlightCfgOrFocus = null) {
    const mod = findModByKey(modId);
    if (!mod) return;

    if (state.wsDrawerOpen) closeWorkshopDrawer();
    cleanupHotkeyListener();
    state.drawerOpen = true;
    state.drawerModId = mod.id;
    state.drawerStandaloneCfg = null;
    state.cfgFocus = normalizeCfgFocus(highlightCfgOrFocus);
    state.cfgHighlightKey = state.cfgFocus ? (state.cfgFocus.key || state.cfgFocus.hotkey || null) : null;

    const hasCfg = Array.isArray(mod.cfg_files) && mod.cfg_files.length > 0;
    const showCfgTab = hasCfg || isCodeMod(mod);
    const hasNpcs = isUgcMod(mod) || (Array.isArray(mod.npc_items) && mod.npc_items.length > 0);

    let targetTab = preferredTab;
    if (targetTab === "config" && !showCfgTab) targetTab = "overview";
    if (targetTab === "npcs" && !hasNpcs) targetTab = "overview";
    state.drawerTab = targetTab;

    $("inspector-backdrop").classList.remove("hidden");
    $("inspector-drawer").classList.remove("hidden");

    refreshOpenDrawerHeader();
    switchDrawerTab(state.drawerTab);
    renderMods();
  }

  function openStandaloneCfgDrawer(fileName, ownerLabel = "全局配置", highlightCfgOrFocus = null) {
    if (state.wsDrawerOpen) closeWorkshopDrawer();
    cleanupHotkeyListener();
    state.drawerOpen = true;
    state.drawerModId = null;
    state.drawerStandaloneCfg = { file: fileName, ownerLabel };
    state.drawerTab = "config";
    state.cfgFocus = normalizeCfgFocus(highlightCfgOrFocus);
    state.cfgHighlightKey = state.cfgFocus ? (state.cfgFocus.key || state.cfgFocus.hotkey || null) : null;

    $("inspector-backdrop").classList.remove("hidden");
    $("inspector-drawer").classList.remove("hidden");

    $("drawer-cover-box").innerHTML = renderCategoryEmblemSvg("code", 30);
    $("drawer-title").textContent = fileName;
    $("drawer-badges-row").innerHTML = `
      <span class="badge badge-indigo">${escapeHtml(ownerLabel)}</span>
      <span class="badge badge-neutral">配置文件</span>
    `;
    $("drawer-quick-actions").innerHTML = "";

    $("dtab-btn-overview").classList.add("hidden");
    $("dtab-btn-npcs").classList.add("hidden");
    $("dtab-btn-config").classList.remove("hidden");

    switchDrawerTab("config");
  }

  function refreshOpenDrawerHeader() {
    if (!state.drawerModId) return;
    const mod = findModByKey(state.drawerModId);
    if (!mod) return;

    const specialMeta = getSpecialNonDeployableMeta(mod);
    const isNonDeployable = Boolean(specialMeta);
    const subtypeBadgesHtml = renderModSubtypeAndSaveBadgesHtml(mod);
    const hasCfg = Array.isArray(mod.cfg_files) && mod.cfg_files.length > 0;
    const hasNpcs = isUgcMod(mod) || (Array.isArray(mod.npc_items) && mod.npc_items.length > 0);
    const npcCount = Array.isArray(mod.npc_items) ? mod.npc_items.length : 0;

    const statusBadgeHtml = isNonDeployable
      ? `<span class="badge ${specialMeta.key === "melonloader_mod" ? "badge-rose" : "badge-neutral"}">${escapeHtml(specialMeta.statusLabel)}</span>`
      : `<span class="badge ${mod.enabled ? "badge-emerald" : "badge-neutral"}">${mod.enabled ? "已启用" : "已停用"}</span>`;

    $("drawer-cover-box").innerHTML = renderModCoverHtml(mod, 30);
    $("drawer-title").textContent = mod.name || mod.id;
    $("drawer-badges-row").innerHTML = `
      ${subtypeBadgesHtml}
      ${statusBadgeHtml}
      ${mod.size_bytes > 0 ? `<span class="badge badge-neutral">${formatBytes(mod.size_bytes)}</span>` : ""}
    `;

    // Quick Action Buttons Bar
    const safeActions = filterSafeCompanionActions(mod);
    const actionBtns = [];

    const hasFolderAct = safeActions.some((a) => a.kind === "open_folder");
    if (!hasFolderAct && mod.source_path) {
      actionBtns.push(`
        <button type="button" class="btn btn-sm ${isNonDeployable ? "btn-primary-soft" : "btn-secondary"} drawer-tool-btn"
          data-tool-action="open_folder" data-mod-id="${escapeHtml(mod.id)}" data-target="${escapeHtml(mod.source_path)}">
          打开目录
        </button>
      `);
    }

    const hasWorkshopAct = safeActions.some((a) => a.kind === "open_workshop");
    if (!hasWorkshopAct && mod.workshop_id) {
      const wsUrl = `steam://url/CommunityFilePage/${mod.workshop_id}`;
      actionBtns.push(`
        <button type="button" class="btn btn-sm btn-secondary drawer-tool-btn"
          data-tool-action="open_workshop" data-mod-id="${escapeHtml(mod.id)}" data-url="${escapeHtml(wsUrl)}">
          Steam 页查看/取消订阅
        </button>
      `);
    }

    for (const act of safeActions) {
      const kind = act.kind || "open_folder";
      const btnCls = kind === "open_url" ? "btn-primary-soft" : "btn-secondary";
      const label = kind === "open_workshop" ? "Steam 页查看/取消订阅" : (act.label || "打开");
      actionBtns.push(`
        <button type="button" class="btn btn-sm ${btnCls} drawer-tool-btn"
          data-tool-action="${escapeHtml(kind)}"
          data-mod-id="${escapeHtml(mod.id)}"
          data-target="${escapeHtml(act.target || act.path || "")}"
          data-url="${escapeHtml(act.url || "")}">
          ${escapeHtml(label)}
        </button>
      `);
    }

    if (mod.source === "local") {
      actionBtns.push(`
        <button type="button" class="btn btn-sm btn-danger-outline" data-delete-local-mod="${escapeHtml(mod.id)}">
          移除本地模组
        </button>
      `);
    }

    $("drawer-quick-actions").innerHTML = actionBtns.join("");

    // Segmented Tabs visibility
    const showCfgTab = hasCfg || isCodeMod(mod);
    $("dtab-btn-overview").classList.remove("hidden");
    $("dtab-btn-config").classList.toggle("hidden", !showCfgTab);
    $("dtab-btn-npcs").classList.toggle("hidden", !hasNpcs);
    $("dtab-btn-npcs").textContent = npcCount > 0 ? `包含角色 (${npcCount})` : "包含角色";
  }

  function switchDrawerTab(tabName) {
    cleanupHotkeyListener();
    state.drawerTab = tabName;

    document.querySelectorAll("#drawer-tabs .drawer-tab").forEach((btn) => {
      btn.classList.toggle("active", btn.dataset.dtab === tabName);
    });
    $("dpanel-overview").classList.toggle("active", tabName === "overview");
    $("dpanel-config").classList.toggle("active", tabName === "config");
    $("dpanel-npcs").classList.toggle("active", tabName === "npcs");

    if (state.drawerStandaloneCfg && tabName === "config") {
      loadAndRenderCfgEditor([state.drawerStandaloneCfg.file], null);
      return;
    }

    const mod = findModByKey(state.drawerModId);
    if (!mod) return;

    if (tabName === "overview") {
      renderDrawerOverviewTab(mod);
    } else if (tabName === "config") {
      const preferredFile = state.cfgFocus && state.cfgFocus.file ? state.cfgFocus.file : null;
      loadAndRenderCfgEditor(mod.cfg_files || [], mod.id, preferredFile);
    } else if (tabName === "npcs") {
      renderDrawerNpcsTab(mod);
    }
  }

  /* ------------------------------------------------------------------------
     Drawer Tab 1: Overview + Formatted Markdown README + Tech Disclosure
     ------------------------------------------------------------------------ */
  function formatSimpleMarkdown(rawText) {
    const lines = String(rawText || "").replace(/\r\n/g, "\n").split("\n");
    const html = [];
    let inCode = false;
    let codeBuf = [];
    let listBuf = [];

    const flushList = () => {
      if (listBuf.length) {
        html.push(`<ul>${listBuf.map((li) => `<li>${li}</li>`).join("")}</ul>`);
        listBuf = [];
      }
    };

    const formatInline = (s) =>
      escapeHtml(s).replace(/`([^`]+)`/g, "<code>$1</code>");

    for (const line of lines) {
      if (line.trim().startsWith("```")) {
        flushList();
        if (inCode) {
          html.push(`<pre>${escapeHtml(codeBuf.join("\n"))}</pre>`);
          codeBuf = [];
          inCode = false;
        } else {
          inCode = true;
        }
        continue;
      }
      if (inCode) {
        codeBuf.push(line);
        continue;
      }

      const trimmed = line.trim();
      if (!trimmed) {
        flushList();
        continue;
      }

      const hMatch = trimmed.match(/^(#{1,4})\s+(.+)$/);
      if (hMatch) {
        flushList();
        const lvl = hMatch[1].length;
        html.push(`<h${lvl}>${formatInline(hMatch[2])}</h${lvl}>`);
        continue;
      }

      const liMatch = trimmed.match(/^[-*•]\s+(.+)$/);
      if (liMatch) {
        listBuf.push(formatInline(liMatch[1]));
        continue;
      }

      flushList();
      html.push(`<p>${formatInline(trimmed)}</p>`);
    }

    flushList();
    if (inCode && codeBuf.length) {
      html.push(`<pre>${escapeHtml(codeBuf.join("\n"))}</pre>`);
    }
    return html.join("") || `<p>暂无说明内容。</p>`;
  }

  async function renderDrawerOverviewTab(mod) {
    const panel = $("dpanel-overview");
    const cleanSummary = formatCleanModSummary(mod);
    const rawSummary = String(mod.summary || "").trim();
    const specialMeta = getSpecialNonDeployableMeta(mod);
    const contracts = (mod.contracts || []).join(", ") || "无";
    const ports = (mod.ports || []).join(", ") || "无";
    const hotkeys = (mod.hotkeys || []).join(", ") || "无";
    const subtypes = getModUgcSubtypes(mod);
    const affectsSave = modAffectsSave(mod);
    const nativeModId = String(mod.native_mod_id || "").trim();

    let guidanceHtml = "";
    if (specialMeta) {
      const guidanceBody = rawSummary || specialMeta.defaultSummary;
      const pwdHint = specialMeta.key === "manual_archive" ? extractArchivePasswordHint(guidanceBody) : "";
      const showExtraNote = Boolean(
        specialMeta.extraNote &&
        !guidanceBody.includes("切勿") &&
        !guidanceBody.includes("请勿混装")
      );
      guidanceHtml = `
        <div class="drawer-guidance-card guidance-${specialMeta.guidanceTone}">
          <div class="drawer-guidance-title">${escapeHtml(specialMeta.guidanceTitle)}</div>
          <p class="drawer-guidance-text">${escapeHtml(guidanceBody)}</p>
          ${showExtraNote ? `<p class="drawer-guidance-note">${escapeHtml(specialMeta.extraNote)}</p>` : ""}
          <div class="drawer-guidance-actions">
            ${
              mod.source_path
                ? `<button type="button" class="btn btn-sm btn-primary-soft" data-overview-open-folder="${escapeHtml(mod.source_path)}" data-mod-id="${escapeHtml(mod.id)}">
                     打开模组目录
                   </button>`
                : ""
            }
            ${
              pwdHint
                ? `<button type="button" class="btn btn-sm btn-secondary" data-copy-archive-pwd="${escapeHtml(pwdHint)}">
                     复制密码 (${escapeHtml(pwdHint)})
                   </button>`
                : ""
            }
          </div>
        </div>
      `;
    }

    panel.innerHTML = `
      ${guidanceHtml}
      ${
        affectsSave
          ? `<div class="inline-alert inline-alert-warning" style="margin-bottom:14px;">
               此模组包含配表修改（<strong>影响存档</strong>），建议启用或停用前先在「存档备份」创建快照。
             </div>`
          : ""
      }
      ${
        specialMeta
          ? (mod.author
              ? `<div class="drawer-summary-box">
                   <div style="font-size:14px;color:var(--text-secondary);">作者：${escapeHtml(mod.author)}${mod.size_bytes > 0 ? ` · 体积 ${formatBytes(mod.size_bytes)}` : ""}</div>
                 </div>`
              : "")
          : `<div class="drawer-summary-box">
               <div>${escapeHtml(cleanSummary)}</div>
               ${mod.author ? `<div style="margin-top:6px;font-size:13.5px;color:var(--text-muted);">作者：${escapeHtml(mod.author)}</div>` : ""}
             </div>`
      }

      <div class="readme-card" data-readme-box>
        <div class="readme-header">
          <span data-readme-title>说明文档</span>
        </div>
        <div class="readme-content" data-readme-body>正在读取模组文档...</div>
      </div>

      <details class="tech-disclosure">
        <summary>技术详情</summary>
        <div class="tech-disclosure-body">
          <div class="tech-kv-row">
            <span class="tech-kv-label">内部类型</span>
            <code class="tech-kv-val">${escapeHtml(mod.mod_type || "unknown")}</code>
          </div>
          ${
            specialMeta
              ? `<div class="tech-kv-row">
                   <span class="tech-kv-label">自动部署</span>
                   <span class="tech-kv-val">不支持（${escapeHtml(specialMeta.statusLabel)}）</span>
                 </div>`
              : ""
          }
          ${
            subtypes.length
              ? `<div class="tech-kv-row">
                   <span class="tech-kv-label">子类型</span>
                   <code class="tech-kv-val">${escapeHtml(subtypes.join(", "))}</code>
                 </div>`
              : ""
          }
          ${
            nativeModId
              ? `<div class="tech-kv-row">
                   <span class="tech-kv-label">原生 ModId</span>
                   <code class="tech-kv-val">${escapeHtml(nativeModId)}</code>
                 </div>`
              : ""
          }
          <div class="tech-kv-row">
            <span class="tech-kv-label">编号 / 工坊 ID</span>
            <code class="tech-kv-val">${escapeHtml(mod.workshop_id || mod.id)}</code>
          </div>
          <div class="tech-kv-row">
            <span class="tech-kv-label">版本</span>
            <span class="tech-kv-val mono">${escapeHtml(mod.version || "1.0.0")}</span>
          </div>
          <div class="tech-kv-row">
            <span class="tech-kv-label">共享契约</span>
            <span class="tech-kv-val mono">${escapeHtml(contracts)}</span>
          </div>
          <div class="tech-kv-row">
            <span class="tech-kv-label">本地端口</span>
            <span class="tech-kv-val mono">${escapeHtml(ports)}</span>
          </div>
          <div class="tech-kv-row">
            <span class="tech-kv-label">默认热键</span>
            <span class="tech-kv-val mono">${escapeHtml(hotkeys)}</span>
          </div>
          <div class="tech-kv-row">
            <span class="tech-kv-label">源目录</span>
            <span class="tech-kv-val mono">${escapeHtml(mod.source_path || "—")}</span>
          </div>
          ${
            mod.source_path
              ? `<div style="text-align:right;">
                   <button type="button" class="btn btn-sm btn-secondary" data-copy-path="${escapeHtml(mod.source_path)}">复制路径</button>
                 </div>`
              : ""
          }
        </div>
      </details>
    `;

    const titleEl = panel.querySelector("[data-readme-title]");
    const bodyEl = panel.querySelector("[data-readme-body]");

    try {
      let doc = state.readmeCache.get(mod.id);
      if (!doc) {
        const q = encodeURIComponent(mod.id);
        doc = await api(`/api/mods/readme?mod_id=${q}`);
        state.readmeCache.set(mod.id, doc);
      }
      if (state.drawerModId !== mod.id || state.drawerTab !== "overview") return;

      if (doc && doc.content && String(doc.content).trim()) {
        titleEl.textContent = doc.filename ? `说明文档 · ${doc.filename}` : "说明文档";
        bodyEl.innerHTML = formatSimpleMarkdown(doc.content);
      } else if (isUgcMod(mod)) {
        const count = Array.isArray(mod.npc_items) ? mod.npc_items.length : 0;
        titleEl.textContent = "外观包概览";
        bodyEl.innerHTML = `<p>此角色外观包共收录 <strong>${count}</strong> 个角色形象槽位，可切换至上方「包含角色」查看全部角色头像并单独指定生效立绘。</p>`;
      } else {
        titleEl.textContent = "说明文档";
        bodyEl.innerHTML = `<p>该模组包未附带独立说明文档。</p>`;
      }
    } catch (_err) {
      if (state.drawerModId !== mod.id || state.drawerTab !== "overview") return;
      titleEl.textContent = "说明文档";
      bodyEl.innerHTML = isUgcMod(mod)
        ? `<p>可切换至「包含角色」标签页查看此外观包收录的全部角色立绘。</p>`
        : `<p>该模组未提供说明文档。</p>`;
    }
  }

  /* ------------------------------------------------------------------------
     Drawer Tab 2: Gale-Style Dual-Mode Visual .cfg Editor
     ------------------------------------------------------------------------ */
  function inferCfgWidget(entry) {
    const w = String(entry.widget || "").toLowerCase();
    const st = String(entry.setting_type || "").toLowerCase();
    const val = String(entry.value ?? "");

    if (Array.isArray(entry.acceptable_values) && entry.acceptable_values.length > 0) {
      if (w === "multi_select" || entry.multi_value) {
        return "multi_select";
      }
      return "select";
    }
    if (w === "hotkey" || w === "shortcut" || st === "keycode" || st === "keyboardshortcut") {
      return "hotkey";
    }
    if (w === "switch" || st === "boolean" || (!st && /^(true|false)$/i.test(val.trim()))) {
      return "switch";
    }
    const hasRange =
      (Array.isArray(entry.range) && entry.range.length === 2) ||
      (entry.range && typeof entry.range === "object" && entry.range.min !== undefined && entry.range.max !== undefined);
    if (w === "slider" || w === "range" || hasRange) {
      return "range";
    }
    if (
      w === "number" ||
      ["int32", "int64", "int16", "byte", "single", "double", "float", "decimal"].includes(st) ||
      (!st && val.trim() !== "" && /^-?\d+(\.\d+)?$/.test(val.trim()))
    ) {
      return "number";
    }
    return "text";
  }

  function formatKeyEventToBepInEx(e, isShortcutType) {
    const code = e.code || "";
    const key = e.key || "";

    if (["Control", "Shift", "Alt", "Meta"].includes(key)) {
      return null; // Wait for main key
    }

    let mainKey = "";
    if (/^F([1-9]|1[0-2])$/.test(code)) mainKey = code;
    else if (/^Key([A-Z])$/.test(code)) mainKey = code.slice(3);
    else if (/^Digit([0-9])$/.test(code)) mainKey = `Alpha${code.slice(5)}`;
    else if (/^Numpad([0-9])$/.test(code)) mainKey = `Keypad${code.slice(6)}`;
    else if (code === "Space") mainKey = "Space";
    else if (code === "Tab") mainKey = "Tab";
    else if (code === "Backquote") mainKey = "BackQuote";
    else if (code === "Minus") mainKey = "Minus";
    else if (code === "Equal") mainKey = "Equals";
    else if (code === "BracketLeft") mainKey = "LeftBracket";
    else if (code === "BracketRight") mainKey = "RightBracket";
    else if (code === "Semicolon") mainKey = "Semicolon";
    else if (code === "Quote") mainKey = "Quote";
    else if (code === "Comma") mainKey = "Comma";
    else if (code === "Period") mainKey = "Period";
    else if (code === "Slash") mainKey = "Slash";
    else if (code === "Backslash") mainKey = "Backslash";
    else if (key.length === 1) mainKey = key.toUpperCase();
    else mainKey = key;

    if (!isShortcutType) {
      return mainKey;
    }

    const parts = [];
    if (e.ctrlKey) parts.push("LeftControl");
    if (e.shiftKey) parts.push("LeftShift");
    if (e.altKey) parts.push("LeftAlt");
    parts.push(mainKey);
    return parts.join(" + ");
  }

  async function loadAndRenderCfgEditor(cfgFiles, modId = null, selectedFile = null) {
    const panel = $("dpanel-config");
    const files = Array.isArray(cfgFiles) ? cfgFiles.filter(Boolean) : [];
    if (!files.length) {
      panel.innerHTML = `<div class="empty-state-compact">首次应用变更并启动游戏加载该扩展后，将自动生成可调参数。</div>`;
      return;
    }

    state.cfgFilesForDrawer = files;
    const targetFile = selectedFile
      ? (files.find((f) => String(f).toLowerCase() === String(selectedFile).toLowerCase()) || files[0])
      : files[0];
    state.cfgCurrentFile = targetFile;
    state.cfgDraft = {};
    state.cfgSearch = "";

    panel.innerHTML = `<div class="empty-state-compact">正在解析 ${escapeHtml(targetFile)} ...</div>`;

    try {
      const fParam = encodeURIComponent(targetFile);
      const mParam = modId ? `&mod_id=${encodeURIComponent(modId)}` : "";
      const detail = await api(`/api/configs/detail?file=${fParam}${mParam}`);
      state.cfgDetail = detail;
      renderCfgEditorDom(modId);
      const drawerBody = $("inspector-drawer").querySelector(".drawer-body");
      if (drawerBody) drawerBody.scrollTop = 0;
    } catch (err) {
      panel.innerHTML = `<div class="empty-state-compact">读取配置文件失败：${escapeHtml(err.message)}</div>`;
    }
  }

  function makeCfgEntryId(section, key) {
    return `${section}:::${key}`;
  }

  function findFocusedCfgEntry(sections, focus) {
    if (!focus || !Array.isArray(sections) || !sections.length) return null;
    const secLow = String(focus.section || "").toLowerCase();
    const keyLow = String(focus.key || "").toLowerCase();
    const hkLow = String(focus.hotkey || "").toLowerCase();

    const flat = [];
    for (const sec of sections) {
      const secName = sec.name || "General";
      for (const entry of sec.entries || []) {
        flat.push({ section: secName, entry, widget: inferCfgWidget(entry) });
      }
    }

    if (secLow && keyLow) {
      const exact = flat.find(
        (x) => x.section.toLowerCase() === secLow && String(x.entry.key || "").toLowerCase() === keyLow
      );
      if (exact) return exact;
    }
    if (keyLow) {
      const byKey = flat.find((x) => String(x.entry.key || "").toLowerCase() === keyLow);
      if (byKey) return byKey;
    }
    if (hkLow) {
      const byHotkeyVal = flat.find(
        (x) =>
          String(x.entry.value ?? "").trim().toLowerCase() === hkLow &&
          (x.widget === "hotkey" || /hotkey|shortcut|keybind|key$/i.test(String(x.entry.key || "")))
      );
      if (byHotkeyVal) return byHotkeyVal;

      const byExactVal = flat.find((x) => String(x.entry.value ?? "").trim().toLowerCase() === hkLow);
      if (byExactVal) return byExactVal;
    }
    if (keyLow || hkLow) {
      const byKeyHint = flat.find(
        (x) => x.widget === "hotkey" || /hotkey|shortcut/i.test(String(x.entry.key || ""))
      );
      if (byKeyHint) return byKeyHint;
    }
    return null;
  }

  function renderCfgEditorDom(modId = null) {
    const panel = $("dpanel-config");
    const detail = state.cfgDetail || {};
    const sections = Array.isArray(detail.sections) ? detail.sections : [];
    const writable = detail.writable !== false;
    const files = state.cfgFilesForDrawer || [];
    const query = state.cfgSearch.trim().toLowerCase();

    const focusedMatch = findFocusedCfgEntry(sections, state.cfgFocus);
    const focusedEntryId = focusedMatch ? makeCfgEntryId(focusedMatch.section, focusedMatch.entry.key) : null;
    const isFilteringToFocused = Boolean(focusedMatch && state.cfgFocus && state.cfgFocus.focusedOnly && !query);

    const fileSelectorHtml = files.length > 1
      ? `<select data-cfg-file-select>
           ${files.map((f) => `<option value="${escapeHtml(f)}" ${f === state.cfgCurrentFile ? "selected" : ""}>${escapeHtml(f)}</option>`).join("")}
         </select>`
      : `<code style="flex:1;padding:8px 11px;">${escapeHtml(state.cfgCurrentFile)}</code>`;

    const readonlyNotice = writable
      ? ""
      : `<div class="inline-alert inline-alert-warning" style="margin-bottom:12px;">
           当前展示源包默认配置预览，点击顶部「应用变更」写入游戏目录后即可修改保存。
         </div>`;

    let focusBannerHtml = "";
    if (focusedMatch) {
      const fSec = focusedMatch.section;
      const fKey = focusedMatch.entry.key;
      const fVal = Object.prototype.hasOwnProperty.call(state.cfgDraft, focusedEntryId)
        ? state.cfgDraft[focusedEntryId]
        : String(focusedMatch.entry.value ?? "");
      const quickBtns = writable
        ? `
            <button type="button" class="btn btn-sm btn-primary-soft" data-cfg-quick-hotkey="F10" data-sec="${escapeHtml(fSec)}" data-key="${escapeHtml(fKey)}">改为 F10</button>
            <button type="button" class="btn btn-sm btn-primary-soft" data-cfg-quick-hotkey="F11" data-sec="${escapeHtml(fSec)}" data-key="${escapeHtml(fKey)}">改为 F11</button>
            <button type="button" class="btn btn-sm btn-secondary" data-cfg-quick-hotkey="None" data-sec="${escapeHtml(fSec)}" data-key="${escapeHtml(fKey)}">设为 None 禁用</button>
          `
        : "";
      focusBannerHtml = `
        <div class="cfg-focus-banner">
          <div class="cfg-focus-banner-title">已定位冲突快捷键：[${escapeHtml(fSec)}] ${escapeHtml(fKey)}（当前：${escapeHtml(fVal || "未绑定")}）</div>
          <div class="cfg-focus-banner-actions">
            ${quickBtns}
            <button type="button" class="btn btn-sm btn-ghost" data-cfg-toggle-focus-filter>
              ${isFilteringToFocused ? "显示全部参数" : "仅看冲突项"}
            </button>
          </div>
        </div>
      `;
    }

    const sectionsHtml = sections
      .map((sec) => {
        const secName = sec.name || "General";
        const entries = (sec.entries || []).filter((e) => {
          const eid = makeCfgEntryId(secName, e.key);
          if (isFilteringToFocused) {
            return eid === focusedEntryId;
          }
          if (!query) return true;
          const blob = `${secName} ${e.key || ""} ${e.description || ""} ${e.value || ""}`.toLowerCase();
          return blob.includes(query);
        });
        if (!entries.length) return "";

        const entriesHtml = entries
          .map((entry) => {
            const entryId = makeCfgEntryId(secName, entry.key);
            const currentVal = Object.prototype.hasOwnProperty.call(state.cfgDraft, entryId)
              ? state.cfgDraft[entryId]
              : String(entry.value ?? "");
            const isModified = String(currentVal) !== String(entry.value ?? "");
            const isFocused = Boolean(focusedEntryId && entryId === focusedEntryId);
            const hasDefault = entry.default_value !== null && entry.default_value !== undefined && String(entry.default_value) !== "";
            const differsFromDefault = hasDefault && String(currentVal) !== String(entry.default_value);
            const widget = inferCfgWidget(entry);
            const disAttr = writable ? "" : "disabled";

            let controlHtml = "";
            if (widget === "switch") {
              const checked = String(currentVal).trim().toLowerCase() === "true";
              controlHtml = `
                <label class="switch">
                  <input type="checkbox" data-cfg-input="switch" data-sec="${escapeHtml(secName)}" data-key="${escapeHtml(entry.key)}" ${checked ? "checked" : ""} ${disAttr} />
                  <span class="switch-slider"></span>
                </label>
              `;
            } else if (widget === "multi_select") {
              const opts = Array.isArray(entry.acceptable_values) ? entry.acceptable_values : [];
              const selectedSet = new Set(
                String(currentVal || "")
                  .split(",")
                  .map((s) => s.trim())
                  .filter(Boolean)
              );
              controlHtml = `
                <div class="cfg-multiselect-group" data-cfg-multigroup data-sec="${escapeHtml(secName)}" data-key="${escapeHtml(entry.key)}">
                  ${opts
                    .map(
                      (opt) => `
                        <label class="cfg-multichip">
                          <input type="checkbox" data-cfg-input="multi_select" data-sec="${escapeHtml(secName)}" data-key="${escapeHtml(entry.key)}"
                            value="${escapeHtml(opt)}" ${selectedSet.has(String(opt)) ? "checked" : ""} ${disAttr} />
                          <span>${escapeHtml(opt)}</span>
                        </label>
                      `
                    )
                    .join("")}
                </div>
              `;
            } else if (widget === "select") {
              const opts = Array.isArray(entry.acceptable_values) ? [...entry.acceptable_values] : [];
              if (currentVal && !opts.some((o) => String(o) === String(currentVal))) {
                opts.unshift(currentVal);
              }
              controlHtml = `
                <select data-cfg-input="select" data-sec="${escapeHtml(secName)}" data-key="${escapeHtml(entry.key)}" ${disAttr}>
                  ${opts.map((opt) => `<option value="${escapeHtml(opt)}" ${String(opt) === String(currentVal) ? "selected" : ""}>${escapeHtml(opt)}</option>`).join("")}
                </select>
              `;
            } else if (widget === "range") {
              const min = Array.isArray(entry.range) ? Number(entry.range[0]) : Number(entry.range.min ?? 0);
              const max = Array.isArray(entry.range) ? Number(entry.range[1]) : Number(entry.range.max ?? 100);
              const isFloat = ["single", "double", "float", "decimal"].includes(String(entry.setting_type || "").toLowerCase());
              const step = isFloat ? "0.05" : "1";
              controlHtml = `
                <div class="cfg-range-row">
                  <input type="range" min="${min}" max="${max}" step="${step}" value="${escapeHtml(currentVal)}"
                    data-cfg-input="range-slider" data-sec="${escapeHtml(secName)}" data-key="${escapeHtml(entry.key)}" ${disAttr} />
                  <input type="number" min="${min}" max="${max}" step="${step}" value="${escapeHtml(currentVal)}"
                    data-cfg-input="range-num" data-sec="${escapeHtml(secName)}" data-key="${escapeHtml(entry.key)}" ${disAttr} />
                </div>
              `;
            } else if (widget === "number") {
              const isInt = ["int32", "int64", "int16", "byte"].includes(String(entry.setting_type || "").toLowerCase());
              const step = isInt ? "1" : "any";
              controlHtml = `
                <input type="number" step="${step}" value="${escapeHtml(currentVal)}"
                  data-cfg-input="number" data-sec="${escapeHtml(secName)}" data-key="${escapeHtml(entry.key)}" ${disAttr} />
              `;
            } else if (widget === "hotkey") {
              const isShortcut = String(entry.setting_type || "").toLowerCase() === "keyboardshortcut";
              controlHtml = `
                <div class="hotkey-capture-row">
                  <button type="button" class="hotkey-capture-btn"
                    data-cfg-hotkey-btn
                    data-shortcut-mode="${isShortcut ? "1" : "0"}"
                    data-sec="${escapeHtml(secName)}"
                    data-key="${escapeHtml(entry.key)}" ${disAttr}>
                    ${escapeHtml(currentVal || "未绑定（点击按键）")}
                  </button>
                  <button type="button" class="btn btn-sm btn-ghost"
                    data-cfg-hotkey-clear data-sec="${escapeHtml(secName)}" data-key="${escapeHtml(entry.key)}" ${disAttr}>
                    清空
                  </button>
                </div>
              `;
            } else {
              controlHtml = `
                <input type="text" value="${escapeHtml(currentVal)}" placeholder="留空"
                  data-cfg-input="text" data-sec="${escapeHtml(secName)}" data-key="${escapeHtml(entry.key)}" ${disAttr} />
              `;
            }

            const resetBtnHtml = hasDefault && writable
              ? `<button type="button" class="cfg-reset-btn ${differsFromDefault ? "has-diff" : ""}"
                   data-cfg-reset data-sec="${escapeHtml(secName)}" data-key="${escapeHtml(entry.key)}"
                   data-default="${escapeHtml(entry.default_value)}"
                   title="默认值: ${escapeHtml(entry.default_value)}">
                   ↺ 默认
                 </button>`
              : "";

            return `
              <div class="cfg-entry-row ${isModified ? "is-modified" : ""} ${isFocused ? "is-focused" : ""}" data-entry-row="${escapeHtml(entryId)}" data-entry-val="${escapeHtml(currentVal)}" data-entry-widget="${escapeHtml(widget)}">
                <div class="cfg-entry-head">
                  <span class="cfg-key-name">${escapeHtml(entry.key)}</span>
                  <div class="cfg-entry-actions">
                    ${widget === "switch" ? controlHtml : ""}
                    ${resetBtnHtml}
                  </div>
                </div>
                ${entry.description ? `<p class="cfg-desc">${escapeHtml(entry.description)}</p>` : ""}
                ${widget !== "switch" ? `<div class="cfg-control-wrap">${controlHtml}</div>` : ""}
              </div>
            `;
          })
          .join("");

        return `
          <div class="cfg-section-card">
            <div class="cfg-section-header">[${escapeHtml(secName)}]</div>
            ${entriesHtml}
          </div>
        `;
      })
      .filter(Boolean)
      .join("");

    const modifiedCount = Object.keys(state.cfgDraft).length;

    panel.innerHTML = `
      <div class="cfg-toolbar">
        <div class="cfg-toolbar-top">
          ${fileSelectorHtml}
          <button type="button" class="btn btn-sm btn-primary" data-cfg-save-btn ${!writable ? "disabled" : ""}>
            保存配置${modifiedCount > 0 ? ` (${modifiedCount})` : ""}
          </button>
        </div>
        <div class="cfg-search-row">
          <input type="search" data-cfg-search-input value="${escapeHtml(state.cfgSearch)}" placeholder="搜索配置项名称或说明..." />
        </div>
      </div>
      ${readonlyNotice}
      ${focusBannerHtml}
      <div data-cfg-sections-wrap>
        ${sectionsHtml || `<div class="empty-state-compact">未找到匹配的配置项</div>`}
      </div>
    `;

    // Focus/scroll highlighted key or hotkey if opened via conflict auto-fix
    if (state.cfgHighlightKey) {
      const targetNeedle = String(state.cfgHighlightKey).toLowerCase();
      state.cfgHighlightKey = null;
      const focusedRow = focusedEntryId
        ? panel.querySelector(`[data-entry-row="${CSS.escape(focusedEntryId)}"]`)
        : null;
      if (focusedRow) {
        focusedRow.scrollIntoView({ behavior: "smooth", block: "center" });
      } else {
        const rows = panel.querySelectorAll("[data-entry-row]");
        for (const r of rows) {
          const rowIdLow = String(r.dataset.entryRow || "").toLowerCase();
          const rowValLow = String(r.dataset.entryVal || "").toLowerCase();
          if (rowIdLow.includes(targetNeedle) || (r.dataset.entryWidget === "hotkey" && rowValLow.includes(targetNeedle))) {
            r.scrollIntoView({ behavior: "smooth", block: "center" });
            r.classList.add("is-focused");
            break;
          }
        }
      }
    }

    // Bind file switcher & search inside panel
    const fileSel = panel.querySelector("[data-cfg-file-select]");
    if (fileSel) {
      fileSel.addEventListener("change", () => {
        loadAndRenderCfgEditor(state.cfgFilesForDrawer, modId, fileSel.value);
      });
    }

    const searchInp = panel.querySelector("[data-cfg-search-input]");
    if (searchInp) {
      searchInp.addEventListener("input", () => {
        state.cfgSearch = searchInp.value;
        const pos = searchInp.selectionStart;
        renderCfgEditorDom(modId);
        const newInp = panel.querySelector("[data-cfg-search-input]");
        if (newInp) {
          newInp.focus();
          try { newInp.setSelectionRange(pos, pos); } catch (_e) {}
        }
      });
    }
  }

  function updateCfgDraftValue(section, key, newVal) {
    const detail = state.cfgDetail || {};
    let origVal = "";
    for (const s of detail.sections || []) {
      if ((s.name || "General") === section) {
        const found = (s.entries || []).find((e) => e.key === key);
        if (found) origVal = String(found.value ?? "");
      }
    }
    const id = makeCfgEntryId(section, key);
    if (String(newVal) === origVal) {
      delete state.cfgDraft[id];
    } else {
      state.cfgDraft[id] = String(newVal);
    }

    const panel = $("dpanel-config");
    const row = panel.querySelector(`[data-entry-row="${CSS.escape(id)}"]`);
    if (row) {
      row.classList.toggle("is-modified", Object.prototype.hasOwnProperty.call(state.cfgDraft, id));
      const resetBtn = row.querySelector("[data-cfg-reset]");
      if (resetBtn) {
        resetBtn.classList.toggle("has-diff", String(newVal) !== String(resetBtn.dataset.default ?? ""));
      }
    }
    const saveBtn = panel.querySelector("[data-cfg-save-btn]");
    if (saveBtn) {
      const cnt = Object.keys(state.cfgDraft).length;
      saveBtn.textContent = `保存配置${cnt > 0 ? ` (${cnt})` : ""}`;
    }
  }

  async function saveCurrentCfgChanges() {
    const entries = Object.entries(state.cfgDraft);
    if (!entries.length) {
      showToast("当前没有待保存的修改", "info", 2000);
      return;
    }

    const updates = entries.map(([compound, value]) => {
      const sepIdx = compound.indexOf(":::");
      return {
        section: compound.slice(0, sepIdx),
        key: compound.slice(sepIdx + 3),
        value: String(value),
      };
    });

    try {
      const res = await api("/api/configs/update", {
        method: "POST",
        body: {
          file: state.cfgCurrentFile,
          updates,
        },
      });
      state.cfgDraft = {};
      if (res.detail) {
        state.cfgDetail = res.detail;
      } else {
        // Reload fresh detail
        const fParam = encodeURIComponent(state.cfgCurrentFile);
        const mParam = state.drawerModId ? `&mod_id=${encodeURIComponent(state.drawerModId)}` : "";
        state.cfgDetail = await api(`/api/configs/detail?file=${fParam}${mParam}`);
      }
      if (Array.isArray(res.conflicts)) {
        state.conflicts = res.conflicts;
      }
      renderCfgEditorDom(state.drawerModId);
      renderConflictsAndOverlaps();
      renderMods();
      updateNavBadges();
      showToast(`已保存 ${state.cfgCurrentFile}`, "success", 2600);
    } catch (err) {
      showToast(`保存配置失败：${err.message}`, "error");
    }
  }

  /* ------------------------------------------------------------------------
     Drawer Tab 3: Included Characters Visual Portrait Grid
     ------------------------------------------------------------------------ */
  function renderDrawerNpcsTab(mod) {
    const panel = $("dpanel-npcs");
    const npcs = Array.isArray(mod.npc_items) ? mod.npc_items : [];
    if (!npcs.length) {
      panel.innerHTML = `<div class="empty-state-compact">未在此模组中检测到角色外观槽位。</div>`;
      return;
    }

    const overlapMap = new Map();
    for (const ov of (state.ugcOverlaps.overlaps || [])) {
      if (ov.target_key) overlapMap.set(ov.target_key, ov);
    }

    const cardsHtml = npcs
      .map((npc) => {
        const targetKey = npc.target_key || "";
        const displayName = npc.display_name || npc.name || "角色外观";
        const subtitle = npc.subtitle || npc.title || (npc.variant_label || "");
        const portraitUrl = Object.prototype.hasOwnProperty.call(npc, "portrait_url")
          ? (npc.portrait_url || "")
          : (targetKey
            ? `/api/media?scope=npc_portrait&mod_id=${encodeURIComponent(mod.id)}&target=${encodeURIComponent(targetKey)}`
            : "");

        const ov = overlapMap.get(targetKey);
        const hasCompetition = ov && Array.isArray(ov.candidates) && ov.candidates.length >= 2;
        const isWinner = hasCompetition
          ? String(ov.effective_winner_mod_id) === String(mod.id)
          : (npc.is_winner !== false && Boolean(mod.enabled));

        let statusHtml = "";
        if (!mod.enabled) {
          statusHtml = `<span class="badge badge-neutral">模组未启用</span>`;
        } else if (hasCompetition && isWinner) {
          statusHtml = `<span class="badge badge-emerald">当前生效 ✓</span>`;
        } else if (hasCompetition && !isWinner) {
          statusHtml = `
            <div style="display:flex;flex-direction:column;gap:6px;align-items:flex-start;">
              <span class="badge badge-amber">被其他外观覆盖</span>
              <button type="button" class="btn btn-sm btn-primary-soft" style="width:100%;"
                data-set-npc-winner="${escapeHtml(mod.id)}" data-target-key="${escapeHtml(targetKey)}">
                设为生效外观
              </button>
            </div>
          `;
        } else {
          statusHtml = `<span class="badge badge-teal">当前生效 ✓</span>`;
        }

        return `
          <div class="drawer-npc-card ${isWinner && mod.enabled ? "is-winner" : ""}">
            <div class="npc-portrait-frame">
              ${renderNpcPortraitHtml(portraitUrl)}
            </div>
            <div class="drawer-npc-body">
              <div class="drawer-npc-name">${escapeHtml(displayName)}</div>
              ${subtitle ? `<div class="drawer-npc-sub">${escapeHtml(subtitle)}</div>` : ""}
              <div style="margin-top:auto;padding-top:4px;">${statusHtml}</div>
            </div>
          </div>
        `;
      })
      .join("");

    panel.innerHTML = `
      <div style="margin-bottom:12px;font-size:14px;color:var(--text-muted);">
        共收录 <strong>${npcs.length}</strong> 个角色形象槽位
      </div>
      <div class="drawer-npc-grid">${cardsHtml}</div>
    `;
  }

  /* ========================================================================
     v2.0 Steam Workshop Browser & Detail Drawer
     ======================================================================== */
  function formatCompactCount(val) {
    const n = Number(val || 0);
    if (!Number.isFinite(n) || n <= 0) return "0";
    if (n >= 10000) {
      const wan = n / 10000;
      return `${wan >= 100 ? wan.toFixed(0) : wan.toFixed(1)} 万`;
    }
    return String(Math.round(n));
  }

  function formatUnixDate(sec) {
    const n = Number(sec || 0);
    if (!Number.isFinite(n) || n <= 0) return "—";
    const d = new Date(n * 1000);
    if (Number.isNaN(d.getTime())) return "—";
    const y = d.getFullYear();
    const m = String(d.getMonth() + 1).padStart(2, "0");
    const day = String(d.getDate()).padStart(2, "0");
    return `${y}-${m}-${day}`;
  }

  function renderFiveStarsSvg(starRating, totalVotes) {
    const rating = Number(starRating || 0);
    const votes = Number(totalVotes || 0);
    if (!Number.isFinite(rating) || rating < 1) {
      return `<span class="ws-no-rating">${votes > 0 ? `${votes} 人评价` : "暂无评价"}</span>`;
    }
    const clamped = Math.min(5, Math.max(1, Math.round(rating)));
    const stars = [];
    for (let i = 1; i <= 5; i += 1) {
      const cls = i <= clamped ? "ws-star-filled" : "ws-star-empty";
      stars.push(`
        <svg class="${cls}" viewBox="0 0 16 16" width="14" height="14" fill="currentColor" aria-hidden="true">
          <path d="M8 1.3l2.02 4.1 4.52.66-3.27 3.19.77 4.5L8 11.62l-4.04 2.13.77-4.5L1.46 6.06l4.52-.66L8 1.3z" />
        </svg>
      `);
    }
    const votesHtml = votes > 0 ? `<span class="ws-votes-text">(${formatCompactCount(votes)})</span>` : "";
    return `<span class="ws-stars-inline" aria-label="${clamped} 星">${stars.join("")}${votesHtml}</span>`;
  }

  function stripSteamBbcodeClient(rawText) {
    return String(rawText || "")
      .replace(/\r\n/g, "\n")
      .replace(/\[h[1-3]\]([\s\S]*?)\[\/h[1-3]\]/gi, "\n$1\n")
      .replace(/\[\*\]/g, "• ")
      .replace(/\[url=[^\]]*\]([\s\S]*?)\[\/url\]/gi, "$1")
      .replace(/\[\/?(?:b|i|u|strike|spoiler|quote|code|list|olist|table|tr|th|td|hr|noparse)(?:=[^\]]*)?\]/gi, "")
      .replace(/\[img\][\s\S]*?\[\/img\]/gi, "")
      .replace(/\n{3,}/g, "\n\n")
      .trim();
  }

  function getWorkshopCategoryMeta(categoryLabel) {
    if (categoryLabel === "角色外观") {
      return { label: "角色外观", badgeCls: "badge-teal", emblemKind: "ugc" };
    }
    if (categoryLabel === "过场影像") {
      return { label: "过场影像", badgeCls: "badge-violet", emblemKind: "video" };
    }
    if (categoryLabel === "配表修改") {
      return { label: "配表修改", badgeCls: "badge-amber", emblemKind: "table" };
    }
    if (categoryLabel === "资源替换") {
      return { label: "资源替换", badgeCls: "badge-sky", emblemKind: "ugc" };
    }
    if (categoryLabel === "MelonLoader 专属") {
      return { label: "MelonLoader 专属", badgeCls: "badge-rose", emblemKind: "melon" };
    }
    if (categoryLabel === "需手动解压") {
      return { label: "需手动解压", badgeCls: "badge-amber", emblemKind: "archive" };
    }
    if (categoryLabel === "素材资源包") {
      return { label: "素材资源包", badgeCls: "badge-sky", emblemKind: "media" };
    }
    if (categoryLabel === "外部工具" || categoryLabel === "辅助工具") {
      return { label: categoryLabel, badgeCls: "badge-neutral", emblemKind: "tool" };
    }
    return { label: "功能扩展", badgeCls: "badge-indigo", emblemKind: "code" };
  }

  function renderWorkshopThumbHtml(item, iconSize = 32) {
    const catMeta = getWorkshopCategoryMeta(item.category_label);
    const fallbackHtml = renderCategoryEmblemSvg(catMeta.emblemKind, iconSize);
    const previewUrl = String(item.preview_url || "").trim();
    if (previewUrl) {
      const thumbSrc = `/api/workshop/thumb?url=${encodeURIComponent(previewUrl)}`;
      return `
        <img class="ws-thumb-img" src="${escapeHtml(thumbSrc)}" alt="" loading="lazy" />
        ${fallbackHtml.replace('class="mod-cover-emblem', 'class="mod-cover-emblem hidden')}
      `;
    }
    if (item.local_cover_url) {
      const localSrc = normalizeMediaOrThumbUrl(item.local_cover_url);
      if (localSrc) {
        return `
          <img class="ws-thumb-img" src="${escapeHtml(localSrc)}" alt="" loading="lazy" />
          ${fallbackHtml.replace('class="mod-cover-emblem', 'class="mod-cover-emblem hidden')}
        `;
      }
    }
    return fallbackHtml;
  }

  function resolveWorkshopLocalMatch(item) {
    const fid = String(item.publishedfileid || item.id || "").trim();
    const localMod = fid
      ? state.mods.find(
          (m) =>
            String(m.workshop_id || "") === fid ||
            String(m.id || "") === fid ||
            (item.local_mod_id && String(m.id || "") === String(item.local_mod_id))
        )
      : null;

    if (localMod) {
      const specialMeta = getSpecialNonDeployableMeta(localMod);
      return {
        installed: true,
        modId: localMod.id,
        enabled: Boolean(localMod.enabled),
        nonDeployable: Boolean(specialMeta),
        specialLabel: specialMeta ? specialMeta.label : "",
        specialBadgeCls: specialMeta ? specialMeta.badgeCls : "badge-neutral",
        hasUpdate: Boolean(item.has_remote_update),
        localMod,
      };
    }
    if (item.is_installed_locally && item.local_mod_id) {
      return {
        installed: true,
        modId: String(item.local_mod_id),
        enabled: Boolean(item.local_enabled),
        nonDeployable: false,
        specialLabel: "",
        specialBadgeCls: "badge-neutral",
        hasUpdate: Boolean(item.has_remote_update),
        localMod: null,
      };
    }
    return {
      installed: false,
      modId: "",
      enabled: false,
      nonDeployable: false,
      specialLabel: "",
      specialBadgeCls: "badge-neutral",
      hasUpdate: false,
      localMod: null,
    };
  }

  function buildSubscribedWorkshopItems() {
    const byId = new Map();
    for (const it of state.wsItems || []) {
      const fid = String(it.publishedfileid || "").trim();
      if (!fid) continue;
      const match = resolveWorkshopLocalMatch(it);
      if (match.installed) {
        byId.set(fid, it);
      }
    }
    for (const m of state.mods || []) {
      const fid = String(m.workshop_id || (String(m.id || "").match(/^\d+$/) ? m.id : "")).trim();
      if (!fid || byId.has(fid)) continue;
      const catMeta = getModCategoryMeta(m);
      byId.set(fid, {
        publishedfileid: fid,
        title: m.name || fid,
        author: m.author || "已订阅工坊模组",
        category_label: catMeta.label,
        short_description: formatCleanModSummary(m),
        preview_url: "",
        local_cover_url: m.cover_url || "",
        file_size_bytes: Number(m.size_bytes || 0),
        time_updated: 0,
        subscriptions: 0,
        favorited: 0,
        star_rating: -1,
        total_votes: 0,
        is_installed_locally: true,
        local_mod_id: m.id,
        local_enabled: Boolean(m.enabled),
        has_remote_update: false,
        steam_protocol_url: `steam://url/CommunityFilePage/${fid}`,
        workshop_page_url: `https://steamcommunity.com/sharedfiles/filedetails/?id=${fid}`,
      });
    }

    let list = Array.from(byId.values());
    const q = state.wsQuery.trim().toLowerCase();
    if (q) {
      list = list.filter((it) =>
        `${it.title || ""} ${it.author || ""} ${it.short_description || ""} ${it.category_label || ""}`
          .toLowerCase()
          .includes(q)
      );
    }
    return list;
  }

  async function loadWorkshopBrowse(targetPage = null) {
    if (targetPage !== null) {
      state.wsPage = Math.max(1, Number(targetPage) || 1);
    }

    state.wsLoading = true;
    state.wsError = "";
    renderWorkshopBrowser();

    try {
      const apiCat = state.wsCategory === "subscribed" ? "all" : state.wsCategory;
      const sortParam = encodeURIComponent(state.wsSort);
      const catParam = encodeURIComponent(apiCat);
      const qParam = encodeURIComponent(state.wsQuery.trim());
      const pageParam = encodeURIComponent(String(state.wsPage));

      const data = await api(`/api/workshop/browse?sort=${sortParam}&category=${catParam}&q=${qParam}&page=${pageParam}`);
      state.wsItems = Array.isArray(data.items) ? data.items : [];
      state.wsPage = Math.max(1, Number(data.page || state.wsPage || 1));
      state.wsTotalPages = Math.max(1, Number(data.total_pages || 1));
      state.wsTotalCount = Math.max(0, Number(data.total_count || state.wsItems.length));
      state.wsProxySummary = String(data.proxy_summary || "").trim();
      state.wsLoadedOnce = true;

      if (state.wsTotalCount > 0 && apiCat === "all" && !state.wsQuery.trim()) {
        const wsBadge = $("badge-workshop");
        wsBadge.textContent = String(state.wsTotalCount);
        wsBadge.classList.remove("hidden");
      }
    } catch (err) {
      state.wsError = err.message || "连接 Steam 创意工坊失败";
      state.wsLoadedOnce = true;
    } finally {
      state.wsLoading = false;
      renderWorkshopBrowser();
    }
  }

  function getDisplayedWorkshopItems() {
    if (state.wsCategory === "subscribed") {
      return buildSubscribedWorkshopItems();
    }
    return state.wsItems || [];
  }

  function renderWorkshopBrowser() {
    // Sync filter & sort pills UI
    document.querySelectorAll("#ws-category-filters .chip").forEach((btn) => {
      btn.classList.toggle("active", btn.dataset.wsCat === state.wsCategory);
    });
    document.querySelectorAll("#ws-sort-filters .ws-sort-pill").forEach((btn) => {
      btn.classList.toggle("active", btn.dataset.wsSort === state.wsSort);
    });

    const proxyBadge = $("ws-proxy-badge");
    if (state.wsProxySummary) {
      proxyBadge.textContent = state.wsProxySummary;
      proxyBadge.classList.remove("hidden");
    } else {
      proxyBadge.classList.add("hidden");
    }

    const grid = $("ws-items-grid");
    const pagBar = $("ws-pagination-bar");
    const summaryEl = $("ws-total-summary");

    if (state.wsLoading && state.wsCategory !== "subscribed") {
      summaryEl.textContent = "正在从 Steam 创意工坊获取列表...";
      grid.innerHTML = `<div class="empty-state ws-grid-span">正在加载创意工坊模组列表...</div>`;
      pagBar.classList.add("hidden");
      return;
    }

    const items = getDisplayedWorkshopItems();

    if (state.wsError && !items.length) {
      summaryEl.textContent = "连接未就绪";
      grid.innerHTML = `
        <div class="empty-state ws-grid-span">
          <div style="margin-bottom:10px;">暂时无法连接 Steam 创意工坊：${escapeHtml(state.wsError)}</div>
          <button type="button" class="btn btn-sm btn-primary" data-ws-retry="1">重新加载</button>
        </div>
      `;
      pagBar.classList.add("hidden");
      return;
    }

    if (state.wsCategory === "subscribed") {
      summaryEl.textContent = `本地已订阅 ${items.length} 款工坊模组`;
      pagBar.classList.add("hidden");
    } else {
      summaryEl.textContent = `共 ${state.wsTotalCount} 款模组 · 第 ${state.wsPage} / ${state.wsTotalPages} 页`;
      pagBar.classList.toggle("hidden", state.wsTotalPages <= 1 && state.wsPage <= 1);
      $("ws-page-indicator").textContent = `第 ${state.wsPage} / ${state.wsTotalPages} 页`;
      $("btn-ws-prev").disabled = state.wsPage <= 1;
      $("btn-ws-next").disabled = state.wsPage >= state.wsTotalPages;
    }

    if (!items.length) {
      grid.innerHTML = `<div class="empty-state ws-grid-span">${
        state.wsCategory === "subscribed"
          ? "当前尚未发现本地已订阅的创意工坊模组。"
          : "没有找到匹配的创意工坊模组，请尝试调整分类或关键词。"
      }</div>`;
      return;
    }

    grid.innerHTML = items
      .map((item) => {
        const fid = String(item.publishedfileid || "");
        const catMeta = getWorkshopCategoryMeta(item.category_label);
        const match = resolveWorkshopLocalMatch(item);
        const isSelected = state.wsDrawerOpen && String(state.wsDrawerItemId) === fid;
        const steamUrl = item.steam_protocol_url || `steam://url/CommunityFilePage/${fid}`;
        const shortDesc = stripSteamBbcodeClient(item.short_description || "") || "点击卡片查看完整模组介绍与统计详情。";
        const sizeLabel = Number(item.file_size_bytes || 0) > 0 ? formatBytes(item.file_size_bytes) : "";
        const subsLabel = Number(item.subscriptions || 0) > 0 ? `订阅 ${formatCompactCount(item.subscriptions)}` : "";

        let actionHtml = "";
        if (match.installed && match.nonDeployable) {
          actionHtml = `
            <span class="badge badge-emerald">已订阅</span>
            <span class="badge ${match.specialBadgeCls}">${escapeHtml(match.specialLabel)}</span>
          `;
        } else if (match.installed) {
          actionHtml = `
            <span class="badge badge-emerald">已订阅</span>
            ${match.hasUpdate ? `<span class="badge badge-amber">有更新</span>` : ""}
            <label class="ws-installed-toggle ws-switch-stop" title="${match.enabled ? "停用此模组" : "启用此模组"}">
              <span class="switch">
                <input type="checkbox" class="ws-local-toggle" data-mod-id="${escapeHtml(match.modId)}" ${match.enabled ? "checked" : ""} />
                <span class="switch-slider"></span>
              </span>
              <span>${match.enabled ? "已启用" : "已停用"}</span>
            </label>
          `;
        } else {
          actionHtml = `
            <button type="button" class="btn btn-sm btn-primary-soft ws-subscribe-btn"
              data-steam-url="${escapeHtml(steamUrl)}" data-file-id="${escapeHtml(fid)}">
              在 Steam 中订阅
            </button>
          `;
        }

        return `
          <article class="ws-card ${isSelected ? "is-selected" : ""}" data-ws-file-id="${escapeHtml(fid)}">
            <div class="ws-card-top">
              <div class="ws-thumb-box">
                ${renderWorkshopThumbHtml(item, 32)}
              </div>
              <div class="ws-card-main">
                <div class="ws-title-row">
                  <span class="ws-item-title">${escapeHtml(item.title || fid)}</span>
                  <span class="badge ${catMeta.badgeCls}">${catMeta.label}</span>
                </div>
                <div class="ws-meta-row">
                  <span>作者：${escapeHtml(item.author || "工坊创作者")}</span>
                  ${renderFiveStarsSvg(item.star_rating, item.total_votes)}
                </div>
                <p class="ws-desc-clamp">${escapeHtml(shortDesc)}</p>
              </div>
            </div>

            <div class="ws-card-footer">
              <div class="ws-stats-pills">
                ${subsLabel ? `<span>${escapeHtml(subsLabel)}</span>` : ""}
                ${subsLabel && sizeLabel ? `<span>·</span>` : ""}
                ${sizeLabel ? `<span>${escapeHtml(sizeLabel)}</span>` : ""}
              </div>
              <div class="ws-action-zone">
                ${actionHtml}
              </div>
            </div>
          </article>
        `;
      })
      .join("");
  }

  function closeWorkshopDrawer() {
    state.wsDrawerOpen = false;
    state.wsDrawerItemId = null;
    $("ws-detail-drawer").classList.add("hidden");
    $("ws-detail-backdrop").classList.add("hidden");
    renderWorkshopBrowser();
  }

  function extractWorkshopDetailRecord(res, fileId) {
    if (!res || typeof res !== "object") return null;
    const fid = String(fileId);
    for (const key of ["details", "items", "publishedfiledetails"]) {
      const val = res[key];
      if (Array.isArray(val)) {
        const hit = val.find((x) => x && String(x.publishedfileid || x.id || "") === fid);
        if (hit) return hit;
      } else if (val && typeof val === "object" && val[fid]) {
        return val[fid];
      }
    }
    if (res[fid] && typeof res[fid] === "object") return res[fid];
    if (String(res.publishedfileid || "") === fid) return res;
    return null;
  }

  function findWorkshopItemById(fileId) {
    const fid = String(fileId || "");
    const inCurrent = getDisplayedWorkshopItems().find((x) => String(x.publishedfileid) === fid);
    if (inCurrent) return inCurrent;
    return (state.wsItems || []).find((x) => String(x.publishedfileid) === fid) || null;
  }

  async function openWorkshopDetailDrawer(fileId) {
    const item = findWorkshopItemById(fileId);
    if (!item) return;

    if (state.drawerOpen) closeDrawer();
    const fid = String(item.publishedfileid);
    state.wsDrawerOpen = true;
    state.wsDrawerItemId = fid;

    $("ws-detail-backdrop").classList.remove("hidden");
    $("ws-detail-drawer").classList.remove("hidden");
    renderWorkshopDetailDrawerContent(item, state.wsDetailsCache.get(fid) || null);
    renderWorkshopBrowser();

    if (!state.wsDetailsCache.has(fid)) {
      try {
        const qId = encodeURIComponent(fid);
        const res = await api(`/api/workshop/details?ids=${qId}`);
        const detail = extractWorkshopDetailRecord(res, fid);
        if (detail) {
          state.wsDetailsCache.set(fid, detail);
          if (state.wsDrawerOpen && state.wsDrawerItemId === fid) {
            renderWorkshopDetailDrawerContent(item, detail);
          }
        }
      } catch (_err) {
        // Keep short_description gracefully if full details call fails
      }
    }
  }

  function renderWorkshopDetailDrawerContent(item, detail = null) {
    const fid = String(item.publishedfileid);
    const merged = { ...item, ...(detail || {}) };
    const catMeta = getWorkshopCategoryMeta(merged.category_label || item.category_label);
    const match = resolveWorkshopLocalMatch(item);
    const steamUrl = item.steam_protocol_url || `steam://url/CommunityFilePage/${fid}`;

    $("ws-drawer-title").textContent = merged.title || item.title || fid;
    $("ws-drawer-badges").innerHTML = `
      <span class="badge ${catMeta.badgeCls}">${catMeta.label}</span>
      ${match.installed ? `<span class="badge badge-emerald">已订阅</span>` : `<span class="badge badge-neutral">未订阅</span>`}
      ${match.hasUpdate ? `<span class="badge badge-amber">有可用更新</span>` : ""}
    `;

    $("ws-drawer-meta").innerHTML = `
      <span>作者：<strong>${escapeHtml(merged.author || item.author || "工坊创作者")}</strong></span>
      ${renderFiveStarsSvg(item.star_rating, item.total_votes)}
    `;

    // Action buttons
    if (match.installed && match.nonDeployable) {
      $("ws-drawer-actions").innerHTML = `
        <span class="badge ${match.specialBadgeCls}" style="margin-right:4px;">${escapeHtml(match.specialLabel)}</span>
        <button type="button" class="btn btn-sm btn-primary-soft" data-ws-jump-local="${escapeHtml(match.modId)}">
          查看使用指引
        </button>
        <button type="button" class="btn btn-sm btn-secondary" data-ws-subscribe-url="${escapeHtml(steamUrl)}">
          Steam 工坊页
        </button>
      `;
    } else if (match.installed) {
      $("ws-drawer-actions").innerHTML = `
        <label class="ws-installed-toggle" style="margin-right:6px;">
          <span class="switch">
            <input type="checkbox" data-ws-drawer-toggle="${escapeHtml(match.modId)}" ${match.enabled ? "checked" : ""} />
            <span class="switch-slider"></span>
          </span>
          <span>${match.enabled ? "已启用" : "已停用"}</span>
        </label>
        <button type="button" class="btn btn-sm btn-primary-soft" data-ws-jump-local="${escapeHtml(match.modId)}">
          本地配置与详情
        </button>
        <button type="button" class="btn btn-sm btn-secondary" data-ws-subscribe-url="${escapeHtml(steamUrl)}">
          Steam 工坊页
        </button>
      `;
    } else {
      $("ws-drawer-actions").innerHTML = `
        <button type="button" class="btn btn-sm btn-primary" data-ws-subscribe-url="${escapeHtml(steamUrl)}">
          在 Steam 中订阅
        </button>
      `;
    }

    // Large 16:9 Banner
    $("ws-drawer-banner").innerHTML = renderWorkshopThumbHtml(merged, 48);

    // Stats Tiles
    const subs = Number(merged.subscriptions ?? item.subscriptions ?? 0);
    const favs = Number(merged.favorited ?? item.favorited ?? 0);
    const sizeBytes = Number(merged.file_size_bytes ?? merged.file_size ?? item.file_size_bytes ?? 0);
    const updatedTs = Number(merged.time_updated ?? item.time_updated ?? 0);

    $("ws-drawer-stats").innerHTML = `
      <div class="ws-stat-tile">
        <span class="ws-stat-tile-label">当前订阅</span>
        <span class="ws-stat-tile-val">${subs > 0 ? formatCompactCount(subs) : "—"}</span>
      </div>
      <div class="ws-stat-tile">
        <span class="ws-stat-tile-label">文件体积</span>
        <span class="ws-stat-tile-val">${sizeBytes > 0 ? formatBytes(sizeBytes) : (favs > 0 ? `${formatCompactCount(favs)} 收藏` : "—")}</span>
      </div>
      <div class="ws-stat-tile">
        <span class="ws-stat-tile-label">最近更新</span>
        <span class="ws-stat-tile-val">${formatUnixDate(updatedTs)}</span>
      </div>
    `;

    // Full BBCode-cleaned Description
    const fullText =
      (detail && (detail.description_text || stripSteamBbcodeClient(detail.description || detail.description_bbcode || ""))) ||
      stripSteamBbcodeClient(item.short_description || "") ||
      "该工坊模组暂未填写详细文字说明。";
    $("ws-drawer-desc").textContent = fullText;
  }

  /* ========================================================================
     Section 2: 调优与诊断 (RimSort Auto-Fix + MO2/Fluffy Visual Resolver)
     ======================================================================== */
  function renderConflictsAndOverlaps() {
    renderActionableIssues();
    renderUgcOverlapResolver();
  }

  function renderActionableIssues() {
    const realIssues = getRealIssues();
    const badge = $("issues-count-badge");
    badge.textContent = String(realIssues.length);
    badge.className = `badge ${realIssues.length > 0 ? "badge-rose" : "badge-emerald"}`;

    const container = $("conflicts-container");
    if (!realIssues.length) {
      container.innerHTML = `
        <div class="healthy-banner">
          <svg viewBox="0 0 36 36" width="36" height="36" fill="none" aria-hidden="true">
            <circle cx="18" cy="18" r="16" stroke="#059669" stroke-width="2" fill="#ECFDF5" />
            <path d="M11.5 18.5l4.2 4.2 8.8-9.2" stroke="#059669" stroke-width="2.4" stroke-linecap="round" stroke-linejoin="round" />
          </svg>
          <div>
            <h4>未发现异常冲突或高危配置</h4>
            <p>代码扩展、共享契约、快捷键与网关配置均处于正常状态。</p>
          </div>
        </div>
      `;
      return;
    }

    container.innerHTML = realIssues
      .map((item) => {
        const sev = normalizeSeverity(item.severity);
        const rawCat = String(item.category || item.dimension || item.type || "").toLowerCase();
        const catLabel = CONFLICT_CATEGORY_LABELS[rawCat] || "环境诊断";
        const conflictId = item.id || item.conflict_id || item.code || "";
        const affected = item.mod_ids || item.mods || item.affected_mods || [];
        const advice = item.advice || item.suggestion || item.remediation || "";

        // Collect structured auto_fix / auto_fixes list
        const fixes = [];
        if (Array.isArray(item.auto_fixes)) {
          fixes.push(...item.auto_fixes);
        } else if (item.auto_fix && typeof item.auto_fix === "object") {
          fixes.push(item.auto_fix);
        }

        let fixBtnsHtml = fixes
          .map((fx) => {
            const paramsJson = fx.params ? JSON.stringify(fx.params) : "{}";
            const isConsoleFix =
              fx.fix_id === "disable_bepinex_console" || conflictId === "baseline:bepinex_console_enabled";
            let btnLabel = fx.label || "一键修复";
            if (isConsoleFix) {
              btnLabel = "禁用启动黑框";
            } else if (fx.kind === "enable_mod") {
              btnLabel = "启用前置模组";
            } else if (fx.kind === "subscribe_workshop") {
              btnLabel = "前往订阅前置";
            }
            return `
              <button type="button" class="btn btn-sm btn-primary"
                data-autofix-btn="1"
                data-conflict-id="${escapeHtml(conflictId)}"
                data-fix-id="${escapeHtml(fx.fix_id || fx.kind || "")}"
                data-fix-kind="${escapeHtml(fx.kind || "")}"
                data-fix-params="${escapeHtml(paramsJson)}">
                ${escapeHtml(btnLabel)}
              </button>
            `;
          })
          .join("");

        // Smart fallback button if backend item didn't attach auto_fix
        if (!fixBtnsHtml) {
          const textBlob = `${rawCat} ${conflictId} ${item.title || ""} ${item.description || ""}`.toLowerCase();
          if (textBlob.includes("interop")) {
            fixBtnsHtml = `<button type="button" class="btn btn-sm btn-secondary" data-fallback-conflict-act="clean_interop">清理缓存</button>`;
          } else if (textBlob.includes("ai_config") || textBlob.includes("空格") || textBlob.includes("whitespace")) {
            fixBtnsHtml = `<button type="button" class="btn btn-sm btn-primary" data-fallback-conflict-act="sync_gateway">修复接口地址</button>`;
          }
        }

        const affectedChipsHtml = affected
          .map((rawId) => {
            const matched = findModByKey(rawId);
            const label = matched ? matched.name : rawId;
            const jumpId = matched ? matched.id : rawId;
            return `<button type="button" class="mod-jump-chip" data-jump-mod="${escapeHtml(jumpId)}">${escapeHtml(label)}</button>`;
          })
          .join("");

        return `
          <div class="conflict-item-card sev-${sev}">
            <div class="conflict-item-top">
              <div class="conflict-item-head">
                <span class="badge ${sev === "error" ? "badge-rose" : "badge-amber"}">${escapeHtml(catLabel)}</span>
                <span class="conflict-item-title">${escapeHtml(item.title || conflictId || "待处理问题")}</span>
              </div>
              <div class="conflict-fix-actions">${fixBtnsHtml}</div>
            </div>
            <p class="conflict-item-desc">${escapeHtml(item.description || item.message || "")}</p>
            ${advice ? `<div class="conflict-advice">${escapeHtml(advice)}</div>` : ""}
            ${affectedChipsHtml ? `<div class="conflict-affected-list">${affectedChipsHtml}</div>` : ""}
          </div>
        `;
      })
      .join("");
  }

  function formatVariantTagFromKey(targetKey) {
    // Extract clean variant branch number if present (e.g. npc_100000_02 -> 化身分支 02), NEVER expose raw spaces/ path!
    const m = String(targetKey || "").match(/npc_\d+_(.+)$/i);
    if (!m) return "";
    return `化身变体 ${m[1].replace(/_/g, "·")}`;
  }

  function renderUgcOverlapResolver() {
    const enabledUgcMods = (state.mods || []).filter((m) => isUgcMod(m) && m.enabled);
    const priorityOrder = Array.isArray(state.ugcOverlaps.priority_order) && state.ugcOverlaps.priority_order.length
      ? state.ugcOverlaps.priority_order
      : enabledUgcMods.map((m) => m.id);

    // Order enabled UGC packs according to priority_order
    const orderedPacks = [];
    const seen = new Set();
    for (const id of priorityOrder) {
      const m = enabledUgcMods.find((x) => String(x.id) === String(id));
      if (m && !seen.has(m.id)) {
        orderedPacks.push(m);
        seen.add(m.id);
      }
    }
    for (const m of enabledUgcMods) {
      if (!seen.has(m.id)) {
        orderedPacks.push(m);
        seen.add(m.id);
      }
    }

    $("ugc-pack-count-badge").textContent = `${orderedPacks.length} 个已启用外观包`;
    const prioListEl = $("ugc-priority-list");

    if (!orderedPacks.length) {
      prioListEl.innerHTML = `<div class="empty-state-compact">当前未启用角色外观包</div>`;
    } else {
      prioListEl.innerHTML = orderedPacks
        .map((pack, idx) => {
          const npcCount = Array.isArray(pack.npc_items) ? pack.npc_items.length : 0;
          return `
            <div class="priority-pack-row" data-prio-mod-id="${escapeHtml(pack.id)}">
              <div class="priority-pack-left">
                <span class="priority-rank-badge">${idx + 1}</span>
                <div class="priority-mini-cover">
                  ${renderModCoverHtml(pack, 22)}
                </div>
                <div>
                  <div class="priority-pack-name">${escapeHtml(pack.name || pack.id)}</div>
                  <div class="priority-pack-meta">${npcCount > 0 ? `包含 ${npcCount} 个角色槽位` : "角色外观包"}${idx === 0 ? " · 默认最高优先级" : ""}</div>
                </div>
              </div>
              <div class="priority-pack-btns">
                <button type="button" class="btn btn-sm btn-secondary" data-prio-move="up" data-idx="${idx}" ${idx === 0 ? "disabled" : ""}>↑ 上移</button>
                <button type="button" class="btn btn-sm btn-secondary" data-prio-move="down" data-idx="${idx}" ${idx === orderedPacks.length - 1 ? "disabled" : ""}>↓ 下移</button>
              </div>
            </div>
          `;
        })
        .join("");
    }

    const activeOverlaps = getActiveOverlaps();
    $("overlaps-count-badge").textContent = `${activeOverlaps.length} 位重叠角色`;

    const overlapsEl = $("ugc-overlaps-list");
    if (!activeOverlaps.length) {
      overlapsEl.innerHTML = `
        <div class="empty-state">
          当前已启用的角色外观包之间没有重叠角色，所有角色外观均独立生效。
        </div>
      `;
      return;
    }

    const overridesMap = state.ugcOverlaps.per_npc_overrides || {};

    overlapsEl.innerHTML = activeOverlaps
      .map((ov) => {
        const targetKey = ov.target_key || "";
        const charName = ov.display_name || "角色外观";
        const variantTag = ov.variant_label || formatVariantTagFromKey(targetKey);
        const winnerId = String(ov.effective_winner_mod_id || "");
        const isManual = ov.resolution_mode === "manual_override" || Boolean(overridesMap[targetKey]);

        const candidatesHtml = (ov.candidates || [])
          .map((cand) => {
            const isWin = String(cand.mod_id) === winnerId;
            const portraitUrl = Object.prototype.hasOwnProperty.call(cand, "portrait_url")
              ? (cand.portrait_url || "")
              : `/api/media?scope=npc_portrait&mod_id=${encodeURIComponent(cand.mod_id)}&target=${encodeURIComponent(targetKey)}`;
            const subtitle = cand.subtitle || cand.title || "";
            return `
              <button type="button" class="portrait-candidate-btn ${isWin ? "is-winning-candidate" : ""}"
                data-pick-winner-mod="${escapeHtml(cand.mod_id)}"
                data-target-key="${escapeHtml(targetKey)}">
                ${isWin ? `<span class="badge badge-emerald candidate-badge-float">当前生效 ✓</span>` : ""}
                <div class="npc-portrait-frame">
                  ${renderNpcPortraitHtml(portraitUrl)}
                </div>
                <div class="candidate-meta-bar">
                  <span class="candidate-mod-name">${escapeHtml(cand.mod_name || cand.mod_id)}</span>
                  ${subtitle ? `<span class="candidate-action-hint">${escapeHtml(subtitle)}</span>` : ""}
                  <span class="candidate-action-hint">${isWin ? "已选为生效立绘" : "点击设为生效立绘"}</span>
                </div>
              </button>
            `;
          })
          .join("");

        return `
          <div class="overlap-char-card">
            <div class="overlap-char-header">
              <div class="overlap-char-title-group">
                <h4 class="overlap-char-name">${escapeHtml(charName)}</h4>
                ${variantTag ? `<span class="badge badge-neutral">${escapeHtml(variantTag)}</span>` : ""}
                <span class="badge ${isManual ? "badge-indigo" : "badge-neutral"}">${isManual ? "已单独锁定" : "跟随包优先级"}</span>
              </div>
              ${
                isManual
                  ? `<button type="button" class="btn btn-sm btn-ghost" data-reset-winner-target="${escapeHtml(targetKey)}">恢复跟随优先级</button>`
                  : ""
              }
            </div>
            <div class="portrait-candidates-grid">${candidatesHtml}</div>
          </div>
        `;
      })
      .join("");
  }

  /* ========================================================================
     Section 3, 4, 5 Renderers (AI Gateway, Backups, Advanced)
     ======================================================================== */
  function detectAiThinkingProvider(settingsUrl = "", modelName = "", upstreamUrl = "") {
    const rawUrl = String(settingsUrl || "").trim().toLowerCase();
    const isLocalGw = rawUrl.includes("127.0.0.1") || rawUrl.includes("localhost");
    const effectiveUrl = isLocalGw ? String(upstreamUrl || "").trim().toLowerCase() : rawUrl;
    const m = String(modelName || "").trim().toLowerCase();
    const probe = `${effectiveUrl} ${m}`;

    if (probe.includes("deepseek")) {
      return {
        key: "deepseek",
        label: "已匹配 DeepSeek",
        badgeCls: "badge-indigo",
        hint: "已匹配 DeepSeek：开启后写入 extra_body.thinking = disabled，并自动清理残留的 reasoning_effort。",
      };
    }
    if (probe.includes("dashscope") || probe.includes("qwen") || probe.includes("tongyi") || probe.includes("aliyuncs")) {
      return {
        key: "qwen",
        label: "已匹配 通义千问",
        badgeCls: "badge-teal",
        hint: "已匹配通义千问：开启后写入 extra_body.enable_thinking = false，并自动清理残留的 reasoning_effort。",
      };
    }
    if (probe.includes("volces") || probe.includes("ark.") || probe.includes("doubao") || probe.includes("bytedance")) {
      return {
        key: "doubao",
        label: "已匹配 火山豆包",
        badgeCls: "badge-indigo",
        hint: "已匹配火山豆包：开启后写入 extra_body.thinking = disabled，并自动清理残留的 reasoning_effort。",
      };
    }
    if (probe.includes("googleapis") || probe.includes("gemini")) {
      return {
        key: "gemini",
        label: "Gemini 请用进阶思考档位",
        badgeCls: "badge-neutral",
        hint: "当前为 Gemini 服务商，可在「AI 进阶参数」设置 reasoning_effort；切至 DeepSeek / 通义千问 / 火山豆包时本开关生效。",
      };
    }
    return {
      key: "other",
      label: "DeepSeek / 通义千问 / 火山豆包",
      badgeCls: "badge-neutral",
      hint: "适用于 DeepSeek、通义千问、火山豆包；保存后写入 ainpc_custom.json 并自动清理跨服务商残留字段。",
    };
  }

  function updateAiThinkingProviderUi() {
    const info = detectAiThinkingProvider(
      $("ai-settings-url").value,
      getSelectedModelValue(),
      $("gw-upstream-url").value
    );
    const badge = $("ai-thinking-provider-badge");
    badge.className = `badge ${info.badgeCls}`;
    badge.textContent = info.label;
    $("ai-thinking-hint").textContent = info.hint;
  }

  function renderAiConfig() {
    const cfg = state.aiConfig || {};
    const gw = cfg.gateway || (state.status && state.status.gateway) || {};
    const settings = cfg.settings || {};
    const ainpc = cfg.ainpc_custom || {};
    const catalog = Array.isArray(cfg.models_catalog) && cfg.models_catalog.length
      ? cfg.models_catalog
      : DEFAULT_MODELS_CATALOG;

    const gwRunning = Boolean(gw.running || gw.is_running);
    $("gw-toggle-switch").checked = gwRunning;

    const statusBadgeClass = `badge ${gwRunning ? "badge-emerald" : "badge-neutral"}`;
    const statusText = gwRunning ? "运行中" : "已停止";
    $("gw-status-badge").className = statusBadgeClass;
    $("gw-status-badge").textContent = statusText;
    $("adv-gw-status-badge").className = statusBadgeClass;
    $("adv-gw-status-badge").textContent = statusText;

    const host = gw.host || "127.0.0.1";
    const port = gw.port || 18765;
    const localUrl = gw.listen_url || gw.local_url || `http://${host}:${port}/v1`;
    $("gw-local-url").textContent = localUrl;
    $("gw-port").value = String(port);

    const upstream = gw.upstream_base || "https://generativelanguage.googleapis.com/v1beta/openai";
    $("gw-upstream-url").value = upstream;

    const presetSelect = $("gw-preset");
    const knownPreset = Array.from(presetSelect.options).some((opt) => opt.value === upstream);
    presetSelect.value = knownPreset ? upstream : "custom";

    const proxyInfo = gw.proxy || gw.system_proxy || gw.detected_proxy;
    const proxyText = typeof proxyInfo === "string"
      ? (proxyInfo || "直连")
      : (proxyInfo && typeof proxyInfo === "object"
        ? (proxyInfo.summary || proxyInfo.https || proxyInfo.http || proxyInfo.status || "直连")
        : "直连");
    $("gw-proxy-value").textContent = proxyText;
    $("gw-hero-proxy-badge").textContent = `代理：${proxyText}`;

    const rawUrl = settings.url ?? "";
    $("ai-settings-url").value = rawUrl;
    const hasWs = Boolean(
      settings.url_has_whitespace ||
      settings.has_url_whitespace ||
      (typeof rawUrl === "string" && rawUrl !== rawUrl.trim())
    );
    $("url-whitespace-alert").classList.toggle("hidden", !hasWs);

    const keyBadge = $("settings-key-badge");
    if (settings.has_api_key) {
      keyBadge.className = "badge badge-emerald";
      keyBadge.textContent = settings.api_key_masked ? `密钥 ${settings.api_key_masked}` : "密钥已配置";
    } else {
      keyBadge.className = "badge badge-amber";
      keyBadge.textContent = "未配置密钥";
    }

    const modelSelect = $("ai-settings-model");
    const currentModel = settings.model || "gemini-helium";
    const optionsHtml = catalog
      .map((item) => {
        const id = typeof item === "string" ? item : (item.id || item.name);
        const desc = typeof item === "string"
          ? item
          : (item.tag ? `${id} · ${item.tag}` : (item.label || id));
        return `<option value="${escapeHtml(id)}">${escapeHtml(desc)}</option>`;
      })
      .join("");
    modelSelect.innerHTML = `${optionsHtml}<option value="__custom__">自定义模型...</option>`;

    const inCatalog = catalog.some((item) => (typeof item === "string" ? item : (item.id || item.name)) === currentModel);
    if (inCatalog) {
      modelSelect.value = currentModel;
      $("custom-model-wrap").classList.add("hidden");
      $("ai-settings-model-custom").value = "";
    } else {
      modelSelect.value = "__custom__";
      $("custom-model-wrap").classList.remove("hidden");
      $("ai-settings-model-custom").value = currentModel;
    }

    const ctxSize = String(settings.context_size ?? settings.contextSize ?? "65536");
    const ctxSelect = $("ai-settings-context");
    if (!Array.from(ctxSelect.options).some((o) => o.value === ctxSize)) {
      const opt = document.createElement("option");
      opt.value = ctxSize;
      opt.textContent = ctxSize;
      ctxSelect.appendChild(opt);
    }
    ctxSelect.value = ctxSize;
    $("ai-settings-apikey").value = "";

    const reasoning =
      ainpc.reasoning_effort ??
      (ainpc.extra_body && ainpc.extra_body.reasoning_effort) ??
      "";
    $("ainpc-reasoning").value = reasoning || "";

    const maxTokens = ainpc.max_tokens ?? "";
    $("ainpc-max-tokens").value = maxTokens === null || maxTokens === undefined ? "" : String(maxTokens);
    $("ainpc-structured-output").checked = Boolean(ainpc.structured_output);

    const extraBody = (ainpc.extra_body && typeof ainpc.extra_body === "object") ? ainpc.extra_body : {};
    const inferredDisableThinking =
      (extraBody.thinking && typeof extraBody.thinking === "object" && String(extraBody.thinking.type || "").toLowerCase() === "disabled") ||
      extraBody.enable_thinking === false;
    const disableThinking = ainpc.disable_thinking !== undefined && ainpc.disable_thinking !== null
      ? Boolean(ainpc.disable_thinking)
      : Boolean(inferredDisableThinking);
    $("ai-disable-thinking").checked = disableThinking;
    $("ainpc-disable-thinking").checked = disableThinking;
    updateAiThinkingProviderUi();
  }

  function renderAiLogs() {
    const logs = state.aiLogs || [];
    $("ai-logs-count").textContent = String(logs.length);

    let rowsHtml = `<tr><td colspan="6" class="table-empty">暂无请求记录</td></tr>`;
    if (logs.length) {
      const sorted = [...logs].reverse();
      rowsHtml = sorted
        .map((entry) => {
          const status = Number(entry.status || 0);
          let statusCls = "badge-neutral";
          if (status >= 200 && status < 300) statusCls = "badge-emerald";
          else if (status >= 400 || status === 0) statusCls = "badge-rose";
          else if (status >= 300) statusCls = "badge-amber";

          const streamTag = entry.stream
            ? `<span class="badge badge-indigo">SSE</span>`
            : `<span class="badge badge-neutral">JSON</span>`;
          const latency = entry.latency_ms !== undefined && entry.latency_ms !== null
            ? `${Math.round(Number(entry.latency_ms))} ms`
            : "—";

          return `
            <tr>
              <td class="mono">${escapeHtml(entry.time || "—")}</td>
              <td class="mono">${escapeHtml(entry.model || "—")}</td>
              <td><span class="mono">${escapeHtml(entry.path || "/v1/chat/completions")}</span> ${streamTag}</td>
              <td><span class="badge ${statusCls}">${status || "ERR"}</span></td>
              <td class="mono">${escapeHtml(latency)}</td>
              <td class="${entry.error_preview ? "text-error" : "text-muted"}">${escapeHtml(entry.error_preview || "正常")}</td>
            </tr>
          `;
        })
        .join("");
    }

    $("ai-logs-tbody").innerHTML = rowsHtml;
    $("adv-ai-logs-tbody").innerHTML = rowsHtml;
  }

  function renderBackups() {
    const container = $("backups-list");
    const backups = state.backups || [];
    if (!backups.length) {
      container.innerHTML = `<div class="empty-state">暂无存档备份快照。点击上方「新建备份」即可打包保护当前存档与游戏设置。</div>`;
      return;
    }

    container.innerHTML = backups
      .map((b) => {
        const id = b.id || b.backup_id || b.filename;
        const isAuto = Boolean(b.auto_created);
        const title = b.note ? b.note : (isAuto ? "启动前自动快照" : "手动存档快照");
        const created = b.created_at || "—";
        const sizeText = formatBytes(b.size_bytes);
        const prof = b.profile_name || "";

        return `
          <div class="backup-item-card">
            <div class="backup-item-info">
              <div class="backup-item-top">
                <span class="backup-item-title">${escapeHtml(title)}</span>
                <span class="badge ${isAuto ? "badge-neutral" : "badge-indigo"}">${isAuto ? "自动备份" : "手动备份"}</span>
                ${prof ? `<span class="badge badge-teal">方案：${escapeHtml(prof)}</span>` : ""}
              </div>
              <div class="backup-item-meta">
                <span>${escapeHtml(created)}</span>
                <span> · ${escapeHtml(sizeText)}</span>
                ${b.filename ? ` · <span class="mono">${escapeHtml(b.filename)}</span>` : ""}
              </div>
            </div>
            <div class="backup-item-actions">
              <button type="button" class="btn btn-sm btn-primary-soft" data-restore-backup="${escapeHtml(id)}">恢复备份</button>
              <button type="button" class="btn btn-sm btn-ghost-danger" data-delete-backup="${escapeHtml(id)}">删除</button>
            </div>
          </div>
        `;
      })
      .join("");
  }

  function renderProfiles() {
    const container = $("profiles-list");
    const profiles = state.profiles || [];
    renderTopProfileDropdown();

    if (!profiles.length) {
      container.innerHTML = `<div class="empty-state">暂无已保存方案</div>`;
      return;
    }

    container.innerHTML = profiles
      .map((p) => {
        const name = p.name || p.id || "未命名方案";
        const isBuiltin = Boolean(p.builtin || p.is_builtin);
        const isActive = name === state.activeProfile || Boolean(p.active);
        const modIds = p.enabled_ids || p.enabled_mods || p.mods || [];
        const modCount = Array.isArray(modIds) ? modIds.length : Number(p.mod_count || 0);

        return `
          <div class="profile-card ${isActive ? "is-active-profile" : ""}">
            <div>
              <div class="profile-card-top">
                <span class="profile-name">${escapeHtml(name)}</span>
                ${isActive ? `<span class="badge badge-emerald">当前方案</span>` : ""}
                <span class="badge ${isBuiltin ? "badge-indigo" : "badge-neutral"}">${isBuiltin ? "内置" : "自定义"}</span>
              </div>
              <div class="profile-meta">${modCount} 个启用模组${p.updated_at ? ` · ${escapeHtml(p.updated_at)}` : ""}</div>
            </div>
            <div class="profile-actions">
              <button type="button" class="btn btn-sm btn-primary profile-apply-btn" data-profile="${escapeHtml(name)}">切换</button>
              ${
                isBuiltin
                  ? ""
                  : `<button type="button" class="btn btn-sm btn-ghost-danger profile-delete-btn" data-profile="${escapeHtml(name)}">删除</button>`
              }
            </div>
          </div>
        `;
      })
      .join("");
  }

  function renderAllConfigsBrowser() {
    const box = $("all-cfg-list");
    const files = state.allConfigs || [];
    if (!files.length) {
      box.innerHTML = `<div class="empty-state-compact">未发现已生成的 .cfg 配置文件</div>`;
      return;
    }

    box.innerHTML = files
      .map((item) => {
        const fileName = typeof item === "string" ? item : (item.file || item.filename || item.name);
        const modId = typeof item === "object" ? (item.mod_id || "") : "";
        const ownerName = typeof item === "object" && item.mod_name
          ? item.mod_name
          : (fileName.toLowerCase() === "bepinex.cfg" ? "BepInEx 核心配置" : "扩展配置");

        return `
          <div class="cfg-file-card">
            <div>
              <div class="cfg-file-name">${escapeHtml(fileName)}</div>
              <div class="cfg-file-owner">${escapeHtml(ownerName)}</div>
            </div>
            <button type="button" class="btn btn-sm btn-secondary"
              data-open-global-cfg="${escapeHtml(fileName)}"
              data-cfg-owner="${escapeHtml(ownerName)}"
              data-cfg-mod-id="${escapeHtml(modId)}">
              编辑
            </button>
          </div>
        `;
      })
      .join("");
  }

  function renderBepinexLog() {
    const log = state.bepinexLog || {};
    const box = $("bepinex-log-box");

    const plugins = log.loaded_plugins || log.plugins || [];
    const errors = log.errors || log.error_lines || [];
    const lines = log.lines || log.recent_lines || log.excerpt || log.tail || [];

    $("log-plugin-count").textContent = `已加载 ${Array.isArray(plugins) ? plugins.length : Number(log.plugin_count || 0)}`;
    const errCount = Array.isArray(errors) ? errors.length : Number(log.error_count || 0);
    const errBadge = $("log-error-count");
    errBadge.textContent = `异常 ${errCount}`;
    errBadge.className = `badge ${errCount > 0 ? "badge-rose" : "badge-emerald"}`;

    if (log.exists === false) {
      box.innerHTML = `<div class="log-placeholder">尚未生成 BepInEx/LogOutput.log（启动一次游戏后自动生成）</div>`;
      return;
    }

    const displayLines = lines.length > 0 ? lines : errors;
    if (!displayLines.length) {
      box.innerHTML = `<div class="log-placeholder">暂无日志内容</div>`;
      return;
    }

    box.innerHTML = displayLines
      .map((line) => {
        const text = typeof line === "string" ? line : (line.text || line.message || JSON.stringify(line));
        const lower = text.toLowerCase();
        let cls = "log-line";
        if (lower.includes("[error") || lower.includes("[fatal") || lower.includes("exception")) {
          cls += " log-line-error";
        } else if (lower.includes("[warn")) {
          cls += " log-line-warn";
        }
        return `<div class="${cls}">${escapeHtml(text)}</div>`;
      })
      .join("");
  }

  function renderPaths() {
    const p = state.paths || {};
    const effective = p.paths || p;
    const overrides = p.overrides || {};

    $("path-steam-root").value = effective.steam_root || "";
    $("path-game-dir").value = effective.game_dir || "";
    $("path-workshop-dir").value = effective.workshop_dir || "";
    $("path-appdata-dir").value = effective.appdata_dir || "";

    const hasOverride = Object.values(overrides).some((v) => Boolean(v && String(v).trim()));
    const badge = $("paths-mode-badge");
    badge.className = `badge ${hasOverride ? "badge-indigo" : "badge-emerald"}`;
    badge.textContent = hasOverride ? "手动指定" : "自动检测";
  }

  function renderRules() {
    const r = state.rules || {};
    const counts = r.counts || r;
    const rawRules = r.rules || r;

    const ver = r.version || r.schema_version || rawRules.version || "1.0.0";
    $("rules-version-badge").textContent = `v${ver}`;
    $("rules-meta-version").textContent = String(ver);
    $("rules-meta-updated").textContent = r.updated_at || r.updated || rawRules.updated_at || "—";
    $("rules-meta-source").textContent = r.source_path || r.source || r.path || "rules/rules.json";

    const knownCount = counts.known_mods ?? (Array.isArray(rawRules.known_mods) ? rawRules.known_mods.length : Object.keys(rawRules.known_mods || {}).length);
    const exclusionsCount = counts.mutual_exclusions ?? (rawRules.mutual_exclusions || []).length;
    const crashesCount = (counts.crash_rules || 0) || (counts.known_crashes || 0) || (rawRules.known_crashes || rawRules.crash_rules || []).length;
    const conflictRules = exclusionsCount + crashesCount + (counts.conflict_rules || 0);
    const contractCount = counts.protected_contracts ?? counts.shared_contracts ?? (rawRules.shared_contracts || rawRules.contract_whitelist || []).length;
    const portHotkeyCount =
      (counts.ports ?? counts.port_registry ?? Object.keys(rawRules.port_registry || rawRules.ports || {}).length) +
      (counts.hotkeys ?? counts.hotkey_registry ?? Object.keys(rawRules.hotkey_registry || rawRules.hotkeys || {}).length);

    $("rule-count-known").textContent = String(knownCount || 0);
    $("rule-count-conflicts").textContent = String(conflictRules || 0);
    $("rule-count-contracts").textContent = String(contractCount || 0);
    $("rule-count-ports").textContent = String(portHotkeyCount || 0);
  }

  /* ========================================================================
     User Actions & Mutations
     ======================================================================== */
  async function handleToggleMod(modId, enabled, checkboxEl) {
    checkboxEl.disabled = true;
    try {
      const res = await api("/api/mods/toggle", {
        method: "POST",
        body: { mod_id: modId, enabled },
      });
      if (Array.isArray(res.mods)) state.mods = res.mods;
      if (Array.isArray(res.conflicts)) state.conflicts = res.conflicts;
      syncDirtyAndProfileFromPayload(res);
      await Promise.all([loadStatus(), loadUgcOverlaps()]);
      renderMods();
      renderConflictsAndOverlaps();
      updateNavBadges();
      if (state.drawerOpen && state.drawerModId === modId) {
        refreshOpenDrawerHeader();
      }
      if (state.activeTab === "workshop" || state.wsDrawerOpen) {
        renderWorkshopBrowser();
        if (state.wsDrawerOpen && state.wsDrawerItemId) {
          const wsItem = findWorkshopItemById(state.wsDrawerItemId);
          if (wsItem) {
            renderWorkshopDetailDrawerContent(wsItem, state.wsDetailsCache.get(String(state.wsDrawerItemId)) || null);
          }
        }
      }
      showToast(`已${enabled ? "启用" : "停用"}，点击顶部「应用变更」写入生效`, "info", 2400);
    } catch (err) {
      checkboxEl.checked = !enabled;
      showToast(`切换失败：${err.message}`, "error");
    } finally {
      checkboxEl.disabled = false;
    }
  }

  async function handleDeploy() {
    const installBepinex = $("chk-install-bepinex").checked;
    const btn = $("btn-top-deploy");
    btn.disabled = true;
    try {
      const res = await api("/api/deploy", {
        method: "POST",
        body: { install_bepinex_if_missing: installBepinex },
      });
      if (res.pending_written || res.pending || res.game_running) {
        showToast(res.message || "游戏正在运行，请先退出游戏后再应用变更。", "warning", 4800);
        return false;
      }
      if (res.success === false || res.ok === false) {
        showToast(res.message || "应用变更未完成，请核对游戏目录。", "error", 4600);
        return false;
      }
      showToast(res.message || "已同步全部模组与角色外观变更", "success", 3000);
      await Promise.all([loadStatus(), loadIngameStatus(), loadMods(), loadUgcOverlaps(), loadAllConfigs()]);
      return true;
    } catch (err) {
      showToast(`应用变更失败：${err.message}`, "error", 4600);
      return false;
    } finally {
      btn.disabled = false;
    }
  }

  function showInteropRebuildBanner(customMessage = "") {
    const defaultMsg =
      "检测到游戏本体已更新，本次首次启动需约 1~2 分钟后台重建适配缓存，请耐心等待勿强关，之后恢复秒开。";
    $("interop-rebuild-text").textContent = customMessage && String(customMessage).trim()
      ? String(customMessage).trim()
      : defaultMsg;
    $("interop-rebuild-banner").classList.remove("hidden");
  }

  async function executeLaunchRequest(mode) {
    try {
      const res = await api("/api/launch", {
        method: "POST",
        body: {
          mode,
          auto_backup: Boolean(state.autoBackupBeforeLaunch),
        },
      });
      if (res.interop_rebuild_pending) {
        state.interopBannerDismissed = false;
        const msg =
          res.interop_stale_message ||
          "检测到游戏本体已更新，本次首次启动需约 1~2 分钟后台重建适配缓存，请耐心等待勿强关，之后恢复秒开。";
        showInteropRebuildBanner(msg);
        showToast(msg, "warning", 6500);
      }
      if (res.ok === false || res.success === false) {
        showToast(res.message || "启动失败，请核对游戏目录。", "error");
      } else {
        showToast(res.message || "正在启动《不问凡尘》", "success", 3000);
        if (state.autoBackupBeforeLaunch) {
          loadBackups().catch(() => {});
        }
      }
    } catch (err) {
      showToast(`启动失败：${err.message}`, "error");
    }
  }

  async function handleToggleIngameUi(enabled, checkboxEl) {
    checkboxEl.disabled = true;
    try {
      const res = await api("/api/ingame/toggle", {
        method: "POST",
        body: { enabled: Boolean(enabled) },
      });
      state.ingameBridge = {
        ...(state.ingameBridge || {}),
        enabled: res.enabled !== undefined ? Boolean(res.enabled) : Boolean(enabled),
        installed: res.installed !== undefined ? Boolean(res.installed) : Boolean(state.ingameBridge && state.ingameBridge.installed),
      };
      syncDirtyAndProfileFromPayload(res);
      await Promise.all([loadStatus(), loadIngameStatus()]);
      renderHeaderStatus();
      renderIngameBridge();
      showToast(
        res.message || (enabled ? "已开启游戏内面板，点击「应用变更」写入生效" : "已关闭游戏内面板，点击「应用变更」移除生效"),
        "info",
        2600
      );
    } catch (err) {
      checkboxEl.checked = !enabled;
      showToast(`设置游戏内面板失败：${err.message}`, "error");
    } finally {
      checkboxEl.disabled = false;
    }
  }

  async function handleUninstallIngameUi() {
    const ok = await confirmAction({
      title: "彻底卸载游戏内盒子",
      message: "将关闭游戏内面板并立即彻底清理游戏目录中的盒子插件、热更器、缓存与配置文件。",
      details: [
        "100% 保留玩家游戏存档、BepInEx 底座与其他已安装模组",
        "请确保游戏主程序 WorldApart.exe 已关闭，以免文件被占用导致残留",
        "如您在 Steam 创意工坊订阅了本盒子，卸载后建议顺手在工坊页面取消订阅",
      ],
      confirmText: "彻底卸载",
      danger: true,
    });
    if (!ok) return;

    const btn = $("btn-uninstall-ingame-ui");
    btn.disabled = true;
    try {
      const res = await api("/api/ingame/uninstall", {
        method: "POST",
        body: {},
      });
      state.ingameBridge = {
        ...(state.ingameBridge || {}),
        enabled: res.enabled !== undefined ? Boolean(res.enabled) : false,
        installed: res.installed !== undefined ? Boolean(res.installed) : false,
      };
      syncDirtyAndProfileFromPayload(res);
      await Promise.all([
        loadStatus().catch(() => {}),
        loadIngameStatus().catch(() => {}),
        loadMods().catch(() => {}),
        loadAllConfigs().catch(() => {}),
      ]);
      renderHeaderStatus();
      renderIngameBridge();

      const failedList = Array.isArray(res.remaining_files)
        ? res.remaining_files
        : (Array.isArray(res.failed_paths) ? res.failed_paths : []);
      if (res.ok === false || res.success === false || failedList.length > 0) {
        const suffix = failedList.length > 0 ? `（残留 ${failedList.length} 项，请关闭游戏后重试）` : "";
        showToast((res.message || "游戏内盒子卸载未完全完成") + suffix, "warning", 5200);
      } else {
        showToast(res.message || "已彻底卸载游戏内盒子（保留存档与其他模组）", "success", 4200);
      }
    } catch (err) {
      showToast(`彻底卸载游戏内盒子失败：${err.message}`, "error", 4800);
    } finally {
      btn.disabled = false;
    }
  }

  async function handleLaunchGame(mode = "steam") {
    $("launch-dropdown").classList.add("hidden");
    $("btn-launch-menu").setAttribute("aria-expanded", "false");

    if (state.dirtyState && state.dirtyState.is_dirty) {
      const decision = await promptDirtyLaunchModal();
      if (!decision || decision === "cancel") return;
      if (decision === "apply_and_launch") {
        const deployedOk = await handleDeploy();
        if (!deployedOk) return;
      }
    }

    await executeLaunchRequest(mode);
  }

  async function handleMoveUgcPriority(index, direction) {
    const enabledUgcMods = (state.mods || []).filter((m) => isUgcMod(m) && m.enabled);
    const currentOrder = Array.isArray(state.ugcOverlaps.priority_order) && state.ugcOverlaps.priority_order.length
      ? [...state.ugcOverlaps.priority_order]
      : enabledUgcMods.map((m) => m.id);

    // Ensure currentOrder matches rendered enabled list
    const cleanOrder = [];
    for (const id of currentOrder) {
      if (enabledUgcMods.some((m) => String(m.id) === String(id)) && !cleanOrder.includes(id)) {
        cleanOrder.push(id);
      }
    }
    for (const m of enabledUgcMods) {
      if (!cleanOrder.includes(m.id)) cleanOrder.push(m.id);
    }

    const targetIdx = direction === "up" ? index - 1 : index + 1;
    if (targetIdx < 0 || targetIdx >= cleanOrder.length) return;

    const tmp = cleanOrder[index];
    cleanOrder[index] = cleanOrder[targetIdx];
    cleanOrder[targetIdx] = tmp;

    try {
      const res = await api("/api/ugc/priority", {
        method: "POST",
        body: { priority_order: cleanOrder },
      });
      if (!applyUgcOverlapsResponse(res)) {
        await loadUgcOverlaps();
      }
      syncDirtyAndProfileFromPayload(res);
      await loadStatus();
      renderConflictsAndOverlaps();
      renderMods();
      showToast("已调整外观包优先级，点击「应用变更」同步至官方 ModRegistry 注册表生效", "success", 2600);
    } catch (err) {
      showToast(`调整优先级失败：${err.message}`, "error");
    }
  }

  async function handleSetUgcWinner(targetKey, winnerModId) {
    try {
      const res = await api("/api/ugc/winner", {
        method: "POST",
        body: {
          target_key: targetKey,
          winner_mod_id: winnerModId || null,
        },
      });
      if (!applyUgcOverlapsResponse(res)) {
        await loadUgcOverlaps();
      }
      syncDirtyAndProfileFromPayload(res);
      await Promise.all([loadStatus(), loadMods()]);
      renderConflictsAndOverlaps();
      if (state.drawerOpen && state.drawerTab === "npcs" && state.drawerModId) {
        const mod = findModByKey(state.drawerModId);
        if (mod) renderDrawerNpcsTab(mod);
      }
      showToast(
        winnerModId ? "已锁定该角色生效立绘，点击「应用变更」同步至官方化身注册表" : "已恢复跟随外观包优先级",
        "success",
        2600
      );
    } catch (err) {
      showToast(`设置角色外观失败：${err.message}`, "error");
    }
  }

  async function handleAutoFixConflict(conflictId, fixId, fixKind, params = {}) {
    if (fixKind === "open_cfg_hotkey" || fixKind === "open_cfg") {
      const modId = params.mod_id || "";
      const fileName = params.cfg_file || params.file || "";
      const sectionName = params.cfg_section || params.section || "";
      const keyName = params.cfg_key || params.key || "";
      const hotkeyVal = params.hotkey || "";
      const focusObj = {
        file: fileName,
        section: sectionName,
        key: keyName,
        hotkey: hotkeyVal,
        focusedOnly: true,
      };
      if (modId && findModByKey(modId)) {
        switchTab("mods");
        openModDrawer(modId, "config", focusObj);
        return;
      }
      if (fileName) {
        openStandaloneCfgDrawer(fileName, "快捷键配置", focusObj);
        return;
      }
    }
    if (fixKind === "open_ugc_resolver") {
      jumpToDiagnosticsSection("diag-overlaps-section");
      return;
    }

    try {
      const res = await api("/api/conflicts/fix", {
        method: "POST",
        body: {
          conflict_id: conflictId,
          fix_id: fixId,
          params,
        },
      });
      if (Array.isArray(res.mods)) state.mods = res.mods;
      if (Array.isArray(res.conflicts)) state.conflicts = res.conflicts;
      if (res.status) state.status = res.status;
      syncDirtyAndProfileFromPayload(res);
      await Promise.all([loadStatus(), loadMods(), loadUgcOverlaps(), loadAiConfig().catch(() => {})]);
      if (fixKind === "subscribe_workshop" || res.kind === "subscribe_workshop") {
        const safeUrl = String(res.url || "").trim();
        if (/^https:\/\/steamcommunity\.com\/sharedfiles\/filedetails\/\?id=\d+$/.test(safeUrl)) {
          window.open(safeUrl, "_blank", "noopener,noreferrer");
          showToast(
            res.message || "已在新标签打开前置模组工坊页，请在 Steam 订阅下载完成后点击「刷新」并应用变更",
            "info",
            4800
          );
        } else {
          showToast(res.message || "未能获取有效的前置模组工坊地址", "warning", 3600);
        }
        return;
      }
      const isConsoleFix =
        fixId === "disable_bepinex_console" || conflictId === "baseline:bepinex_console_enabled";
      const successMsg = isConsoleFix
        ? "已写入配置，下次启动游戏不再弹出黑框（不影响当前运行）"
        : (fixKind === "enable_mod" ? (res.message || "已启用前置模组，点击「应用变更」生效") : (res.message || "已完成自动修复"));
      showToast(successMsg, "success", isConsoleFix ? 4200 : 3000);
    } catch (err) {
      showToast(`自动修复失败：${err.message}`, "error");
    }
  }

  function readFileAsBase64(file) {
    return new Promise((resolve, reject) => {
      const reader = new FileReader();
      reader.onload = () => {
        const result = String(reader.result || "");
        const commaIdx = result.indexOf(",");
        resolve(commaIdx >= 0 ? result.slice(commaIdx + 1) : result);
      };
      reader.onerror = () => reject(new Error("读取本地压缩包失败"));
      reader.readAsDataURL(file);
    });
  }

  async function handleImportZipFile(file) {
    if (!file) return;
    if (!String(file.name || "").toLowerCase().endsWith(".zip")) {
      showToast("请选择 .zip 格式的模组压缩包", "warning");
      return;
    }

    showToast(`正在导入 ${file.name} ...`, "info", 2800);
    try {
      let res;
      if (file.size <= 160 * 1024 * 1024) {
        const b64 = await readFileAsBase64(file);
        res = await api("/api/mods/import", {
          method: "POST",
          body: {
            filename: file.name,
            data_base64: b64,
          },
        });
      } else {
        res = await api("/api/mods/import", {
          method: "POST",
          headers: {
            "Content-Type": "application/octet-stream",
            "X-Filename": encodeURIComponent(file.name),
          },
          rawBody: file,
        });
      }

      syncDirtyAndProfileFromPayload(res);
      await Promise.all([loadStatus(), loadMods(), loadUgcOverlaps()]);
      switchTab("mods");
      showToast(res.message || `已导入模组「${file.name}」`, "success", 3400);
      if (res.mod_id && findModByKey(res.mod_id)) {
        openModDrawer(res.mod_id, "overview");
      }
    } catch (err) {
      showToast(`导入失败：${err.message}`, "error", 4500);
    }
  }

  async function handleDeleteLocalMod(modId) {
    const mod = findModByKey(modId);
    if (!mod || mod.source !== "local") return;

    const ok = await confirmAction({
      title: "移除本地模组包",
      message: `确定移除本地导入的「${mod.name || mod.id}」？如已写入游戏目录将自动一并清理。`,
      confirmText: "确认移除",
      danger: true,
    });
    if (!ok) return;

    try {
      const res = await api("/api/mods/delete", {
        method: "POST",
        body: { mod_id: modId },
      });
      closeDrawer();
      syncDirtyAndProfileFromPayload(res);
      await Promise.all([loadStatus(), loadMods(), loadUgcOverlaps()]);
      showToast("已移除本地模组包", "success", 2600);
    } catch (err) {
      showToast(`移除失败：${err.message}`, "error");
    }
  }

  async function handleOpenToolAction({ action, modId = "", target = "", url = "" }) {
    if (!target && !url && action === "open_folder") {
      showToast("目录路径为空，请先核对目录设置", "warning");
      return;
    }
    try {
      const res = await api("/api/tools/open", {
        method: "POST",
        body: {
          action,
          mod_id: modId || undefined,
          target: target || undefined,
          url: url || undefined,
        },
      });
      if (res.ok === false || res.success === false) {
        showToast(res.message || "无法打开目标，若为控制台请确认游戏已启动", "warning", 3600);
      } else if (res.message) {
        showToast(res.message, "success", 2200);
      }
    } catch (err) {
      showToast(`打开失败：${err.message}`, "error", 3600);
    }
  }

  async function handleCreateBackup() {
    const noteInput = $("backup-note-input");
    const note = noteInput.value.trim();
    const btn = $("btn-create-backup");
    btn.disabled = true;
    try {
      const res = await api("/api/backups/create", {
        method: "POST",
        body: { note },
      });
      noteInput.value = "";
      await loadBackups();
      showToast(res.message || "已创建存档与配置备份快照", "success", 3000);
    } catch (err) {
      showToast(`创建备份失败：${err.message}`, "error");
    } finally {
      btn.disabled = false;
    }
  }

  async function handleRestoreBackup(backupId) {
    const ok = await confirmAction({
      title: "恢复存档备份",
      message: "确定将存档与游戏设置回滚至该快照状态？",
      details: [
        "请确保游戏主程序 WorldApart.exe 已关闭",
        "恢复前系统会自动为当前状态创建一份保护快照",
      ],
      confirmText: "确认恢复",
      danger: false,
    });
    if (!ok) return;

    try {
      const res = await api("/api/backups/restore", {
        method: "POST",
        body: { backup_id: backupId },
      });
      await Promise.all([loadBackups(), loadStatus(), loadMods(), loadUgcOverlaps(), loadAiConfig().catch(() => {})]);
      showToast(res.message || "已恢复至所选存档快照", "success", 3600);
    } catch (err) {
      showToast(`恢复失败：${err.message}`, "error", 4500);
    }
  }

  async function handleDeleteBackup(backupId) {
    const ok = await confirmAction({
      title: "删除备份快照",
      message: "确定删除该历史备份文件？此操作不可撤销。",
      confirmText: "删除快照",
      danger: true,
    });
    if (!ok) return;

    try {
      await api("/api/backups/delete", {
        method: "POST",
        body: { backup_id: backupId },
      });
      await loadBackups();
      showToast("已删除备份快照", "info", 2200);
    } catch (err) {
      showToast(`删除失败：${err.message}`, "error");
    }
  }

  async function handleRescueVanilla() {
    const ok = await confirmAction({
      title: "还原原版",
      message: "将关闭插件注入并清空官方化身注册表中的模组启用项，使游戏回到纯净原版状态。",
      details: [
        "100% 保留玩家游戏存档与进度",
        "保留创意工坊订阅源文件与已调好的 .cfg 配置",
        "后续点击「应用变更」可随时重新启用模组",
      ],
      confirmText: "还原原版",
      danger: true,
    });
    if (!ok) return;

    try {
      const res = await api("/api/rescue/vanilla", { method: "POST", body: {} });
      if (res.ok === false || res.success === false) {
        showToast(res.message || "未能完成还原", "warning", 4000);
      } else {
        showToast(res.message || "已还原为纯净原版状态", "success", 3800);
      }
      await Promise.all([loadStatus(), loadMods(), loadUgcOverlaps()]);
    } catch (err) {
      showToast(`还原失败：${err.message}`, "error");
    }
  }

  async function handleCleanInterop() {
    const ok = await confirmAction({
      title: "清理 Interop 缓存",
      message: "清理 BepInEx/interop 缓存目录后，下次启动游戏将自动重新生成。",
      details: [
        "适用于游戏版本更新后的插件兼容恢复",
        "不影响存档、角色外观或模组配置文件",
      ],
      confirmText: "清理缓存",
      danger: false,
    });
    if (!ok) return;

    try {
      const res = await api("/api/interop/clean", { method: "POST", body: {} });
      if (res.ok === false || res.success === false) {
        showToast(res.message || "未能清理缓存", "warning", 3800);
      } else {
        showToast(res.message || "已清理 Interop 缓存", "success", 3400);
      }
      await Promise.all([loadStatus(), loadConflicts()]);
    } catch (err) {
      showToast(`清理失败：${err.message}`, "error");
    }
  }

  function getSelectedModelValue() {
    const sel = $("ai-settings-model").value;
    if (sel === "__custom__") {
      return $("ai-settings-model-custom").value.trim();
    }
    return sel;
  }

  async function handleTestAiConnection() {
    const model = getSelectedModelValue() || "gemini-3.5-flash-lite";
    const apiKey = $("ai-settings-apikey").value.trim();
    const btn = $("btn-gw-test");
    btn.disabled = true;
    try {
      const body = { model };
      if (apiKey) body.api_key = apiKey;
      const res = await api("/api/ai/test", {
        method: "POST",
        body,
      });
      const testRes = res.test_result || res;
      if (res.ok === false || testRes.ok === false) {
        showToast(testRes.error || testRes.message || "上游连接测试未通过", "error", 4200);
      } else {
        const latency = testRes.latency_ms ? ` (${Math.round(testRes.latency_ms)} ms)` : "";
        showToast(`AI 接口连通正常${latency}`, "success", 3200);
      }
    } catch (err) {
      showToast(`连接测试失败：${err.message}`, "error", 4200);
    } finally {
      btn.disabled = false;
    }
  }

  async function handleGatewayAction(action) {
    if (action === "test") {
      await handleTestAiConnection();
      return;
    }

    const port = Number($("gw-port").value) || 18765;
    const upstreamBase = $("gw-upstream-url").value.trim();
    try {
      const res = await api("/api/ai/gateway", {
        method: "POST",
        body: {
          action,
          port,
          upstream_base: upstreamBase || undefined,
        },
      });
      const actionMap = { start: "已启动", stop: "已停止", restart: "已重启" };
      showToast(res.message || `本地网关${actionMap[action] || ""}`, "success", 2600);
      await Promise.all([loadStatus(), loadAiConfig()]);
    } catch (err) {
      showToast(`网关操作失败：${err.message}`, "error");
      await loadAiConfig().catch(() => {});
    }
  }

  async function saveAiSettings({ syncToGateway = false } = {}) {
    const localUrl = $("gw-local-url").textContent.trim() || "http://127.0.0.1:18765/v1";
    const url = syncToGateway ? localUrl : $("ai-settings-url").value.trim();
    const model = getSelectedModelValue();
    const contextSize = Number($("ai-settings-context").value) || 65536;
    const apiKey = $("ai-settings-apikey").value.trim();
    const disableThinking = Boolean($("ai-disable-thinking").checked);

    const payload = {
      settings: {
        url,
        model,
        context_size: contextSize,
      },
      ainpc_custom: {
        disable_thinking: disableThinking,
      },
      sync_to_local_gateway: syncToGateway,
      gateway_url: localUrl,
    };
    if (apiKey) {
      payload.settings.api_key = apiKey;
    }

    try {
      const res = await api("/api/ai/config", {
        method: "POST",
        body: payload,
      });
      showToast(res.message || (syncToGateway ? "已同步至本地网关" : "已保存 AI 配置"), "success", 2800);
      await Promise.all([loadAiConfig(), loadConflicts()]);
    } catch (err) {
      showToast(`保存失败：${err.message}`, "error");
    }
  }

  async function saveAinpcCustom() {
    const reasoningEffort = $("ainpc-reasoning").value;
    const maxTokensRaw = $("ainpc-max-tokens").value.trim();
    const maxTokens = maxTokensRaw === "" ? null : Number(maxTokensRaw);
    const structuredOutput = $("ainpc-structured-output").checked;
    const disableThinking = Boolean($("ainpc-disable-thinking").checked);

    try {
      const res = await api("/api/ai/config", {
        method: "POST",
        body: {
          ainpc_custom: {
            reasoning_effort: reasoningEffort,
            max_tokens: maxTokens,
            structured_output: structuredOutput,
            disable_thinking: disableThinking,
          },
        },
      });
      showToast(res.message || "已保存对话生成参数", "success", 2800);
      await loadAiConfig();
    } catch (err) {
      showToast(`保存失败：${err.message}`, "error");
    }
  }

  async function handleClearAiLogs() {
    try {
      const res = await api("/api/ai/logs/clear", { method: "POST", body: {} });
      state.aiLogs = Array.isArray(res.logs) ? res.logs : [];
      renderAiLogs();
      showToast("已清空请求日志", "info", 2000);
    } catch (err) {
      showToast(`清空失败：${err.message}`, "error");
    }
  }

  function isBuiltinProfileName(rawName) {
    const target = String(rawName || "").trim();
    if (!target) return false;
    if (target === "纯净原版") return true;
    return (state.profiles || []).some(
      (p) => Boolean(p && (p.builtin || p.is_builtin)) && String(p.name || p.id || "").trim() === target
    );
  }

  async function saveProfileByName(rawName) {
    const name = String(rawName || "").trim();
    if (!name) {
      showToast("请输入方案名称", "warning");
      return false;
    }
    if (isBuiltinProfileName(name)) {
      showToast(`内置方案「${name}」受保护，不可覆盖，请换用其他名称`, "warning", 3200);
      return false;
    }
    try {
      await api("/api/profiles/save", {
        method: "POST",
        body: { name },
      });
      state.activeProfile = name;
      await Promise.all([loadProfiles(), loadStatus()]);
      showToast(`已保存方案「${name}」`, "success", 2600);
      return true;
    } catch (err) {
      showToast(`保存方案失败：${err.message}`, "error");
      return false;
    }
  }

  async function handleApplyProfile(name) {
    $("top-profile-dropdown").classList.add("hidden");
    $("btn-top-profile").setAttribute("aria-expanded", "false");
    try {
      const res = await api("/api/profiles/apply", {
        method: "POST",
        body: { name },
      });
      state.activeProfile = name;
      syncDirtyAndProfileFromPayload(res);
      await Promise.all([loadStatus(), loadMods(), loadUgcOverlaps(), loadProfiles()]);
      showToast(`已切换至方案「${name}」，点击「应用变更」生效`, "success", 3200);
    } catch (err) {
      showToast(`切换方案失败：${err.message}`, "error");
    }
  }

  async function handleDeleteProfile(name) {
    if (isBuiltinProfileName(name)) {
      showToast(`内置方案「${name}」受保护，不可删除`, "warning", 2800);
      return;
    }
    const ok = await confirmAction({
      title: "删除方案",
      message: `确定删除方案「${name}」？不会删除任何已安装的模组文件。`,
      confirmText: "删除",
      danger: true,
    });
    if (!ok) return;

    try {
      await api("/api/profiles/delete", {
        method: "POST",
        body: { name },
      });
      showToast(`已删除方案「${name}」`, "info");
      await Promise.all([loadProfiles(), loadStatus()]);
    } catch (err) {
      showToast(`删除失败：${err.message}`, "error");
    }
  }

  /* ========================================================================
     v1.2.0 Profile Share Code (Export / Decode Preflight / Import)
     ======================================================================== */
  async function handleExportShareCode() {
    const btn = $("btn-share-export");
    const includeCfg = $("chk-share-export-cfg").checked;
    btn.disabled = true;
    try {
      const res = await api("/api/profiles/share/export", {
        method: "POST",
        body: {
          profile_name: state.activeProfile || undefined,
          include_cfg_overrides: includeCfg,
        },
      });
      const code = String(res.share_code || "");
      const stats = res.summary || res.stats || {};
      const preview =
        res.preview ||
        res.short_preview ||
        `已生成分享码（工坊模组 ${stats.workshop_mod_count || 0} 项，配置差异 ${stats.cfg_override_count || 0} 项，长度 ${code.length} 字符）`;

      $("share-export-preview").textContent = preview;
      $("share-export-textarea").value = code;
      $("share-export-result").classList.remove("hidden");
      showToast("已生成方案分享码，可点击一键复制分享", "success", 2800);
    } catch (err) {
      showToast(`生成分享码失败：${err.message}`, "error", 4000);
    } finally {
      btn.disabled = false;
    }
  }

  function renderSharePreflightReport(data) {
    state.shareDecodedData = data;
    const box = $("share-preflight-box");
    const listsEl = $("share-preflight-lists");
    const warnEl = $("share-preflight-online-warn");

    const payload = data.payload || {};
    const summary = data.summary || {};
    const installed = Array.isArray(data.installed) ? data.installed : [];
    const toSub = Array.isArray(data.to_subscribe) ? data.to_subscribe : [];
    const unavailable = Array.isArray(data.unavailable_or_private_skip) ? data.unavailable_or_private_skip : [];
    const updated = Array.isArray(data.updated_version_hint) ? data.updated_version_hint : [];
    const localHints = Array.isArray(data.local_mods_hint) ? data.local_mods_hint : [];
    const cfgCount = Number(data.cfg_override_count ?? summary.cfg_override_count ?? 0);

    $("share-preflight-preview").textContent =
      data.preview ||
      data.short_preview ||
      `方案「${payload.name || "分享方案"}」：已安装 ${installed.length} · 待订阅 ${toSub.length} · 跳过 ${unavailable.length}`;

    if (data.online_error) {
      warnEl.textContent = `离线预检提示：未能在线核验全部工坊状态（${data.online_error}），仍可正常导入。`;
      warnEl.classList.remove("hidden");
    } else {
      warnEl.classList.add("hidden");
    }

    const blocks = [];

    if (installed.length) {
      blocks.push(`
        <div class="share-group-block">
          <div class="share-group-head">
            <span class="badge badge-emerald">已安装 ${installed.length}</span>
            <span>导入后将自动纳入该方案</span>
          </div>
          ${installed
            .map(
              (it) => `
                <div class="share-item-row">
                  <span class="share-item-title">${escapeHtml(it.title || it.id)}</span>
                  <span class="badge badge-neutral mono">#${escapeHtml(it.id)}</span>
                </div>
              `
            )
            .join("")}
        </div>
      `);
    }

    if (toSub.length) {
      blocks.push(`
        <div class="share-group-block">
          <div class="share-group-head">
            <span class="badge badge-indigo">待订阅 ${toSub.length}</span>
            <span>需在 Steam 订阅下载后启用</span>
          </div>
          ${toSub
            .map((it) => {
              const steamUrl = it.steam_url || `steam://url/CommunityFilePage/${it.id}`;
              const webUrl = it.workshop_url || `https://steamcommunity.com/sharedfiles/filedetails/?id=${it.id}`;
              return `
                <div class="share-item-row">
                  <span class="share-item-title">${escapeHtml(it.title || it.id)}</span>
                  <div class="card-actions">
                    <button type="button" class="btn btn-sm btn-primary-soft" data-share-open-steam="${escapeHtml(steamUrl)}">Steam 订阅</button>
                    <button type="button" class="btn btn-sm btn-ghost" data-share-open-web="${escapeHtml(webUrl)}">网页查看</button>
                  </div>
                </div>
              `;
            })
            .join("")}
        </div>
      `);
    }

    if (unavailable.length) {
      blocks.push(`
        <div class="share-group-block">
          <div class="share-group-head">
            <span class="badge badge-rose">已下架或私有将跳过 ${unavailable.length}</span>
          </div>
          ${unavailable
            .map(
              (it) => `
                <div class="share-item-row">
                  <span class="share-item-title">${escapeHtml(it.title || it.id)}</span>
                  <span class="share-item-reason">${escapeHtml(it.reason || "无法访问，将自动跳过")}</span>
                </div>
              `
            )
            .join("")}
        </div>
      `);
    }

    if (updated.length) {
      blocks.push(`
        <div class="share-group-block">
          <div class="share-group-head">
            <span class="badge badge-amber">版本更新提示 ${updated.length}</span>
            <span>远端或分享者版本较本机更新</span>
          </div>
          ${updated
            .map(
              (it) => `
                <div class="share-item-row">
                  <span class="share-item-title">${escapeHtml(it.title || it.id)}</span>
                  <span class="badge badge-amber">建议检查更新</span>
                </div>
              `
            )
            .join("")}
        </div>
      `);
    }

    if (localHints.length) {
      blocks.push(`
        <div class="share-group-block">
          <div class="share-group-head">
            <span class="badge badge-neutral">外部本地模组提示 ${localHints.length}</span>
            <span>非工坊包，缺失项需手动导入 .zip</span>
          </div>
          ${localHints
            .map(
              (lh) => `
                <div class="share-item-row">
                  <span class="share-item-title">${escapeHtml(lh.name || lh.slug)}</span>
                  <span class="badge ${lh.installed ? "badge-emerald" : "badge-amber"}">${lh.installed ? "本机已有" : "需自行补充"}</span>
                </div>
              `
            )
            .join("")}
        </div>
      `);
    }

    listsEl.innerHTML = blocks.join("") || `<div class="empty-state-compact">该分享码仅包含基础方案设置</div>`;

    const suggestedName = String(payload.name || "导入方案").trim();
    $("share-import-profile-name").value = isBuiltinProfileName(suggestedName)
      ? `${suggestedName}_导入`
      : suggestedName;

    $("chk-share-import-cfg").checked = false;
    $("share-import-cfg-label").textContent =
      cfgCount > 0
        ? `同步导入 ${cfgCount} 项 .cfg 参数覆盖（不影响框架与 AI 密钥）`
        : "同步导入 .cfg 参数覆盖（当前分享码未附带 .cfg 覆盖）";
    $("chk-share-import-cfg").disabled = cfgCount <= 0;

    box.classList.remove("hidden");
  }

  async function handleDecodeShareCode() {
    const rawCode = $("share-import-input").value.trim();
    if (!rawCode) {
      showToast("请先粘贴 FCMM2: 或 FCMM1: 开头的分享码", "warning");
      $("share-import-input").focus();
      return;
    }
    const btn = $("btn-share-decode");
    btn.disabled = true;
    $("share-post-import-box").classList.add("hidden");
    try {
      const res = await api("/api/profiles/share/decode", {
        method: "POST",
        body: { code: rawCode, online_check: true },
      });
      renderSharePreflightReport(res);
      showToast("预检完成，请核对清单后点击「导入并保存方案」", "success", 2800);
    } catch (err) {
      $("share-preflight-box").classList.add("hidden");
      showToast(`分享码解析失败：${err.message}`, "error", 4500);
    } finally {
      btn.disabled = false;
    }
  }

  async function handleImportShareCode() {
    const rawCode = $("share-import-input").value.trim();
    if (!rawCode) {
      showToast("请先粘贴有效的分享码", "warning");
      return;
    }
    const profName = $("share-import-profile-name").value.trim();
    if (profName && isBuiltinProfileName(profName)) {
      showToast(`内置方案「${profName}」受保护，不可覆盖，请换用其他名称`, "warning", 3200);
      return;
    }
    const applyCfg = $("chk-share-import-cfg").checked && !$("chk-share-import-cfg").disabled;
    const btn = $("btn-share-import");
    btn.disabled = true;
    try {
      const res = await api("/api/profiles/share/import", {
        method: "POST",
        body: {
          code: rawCode,
          apply_cfg_overrides: applyCfg,
          profile_name: profName || undefined,
          online_check: false,
        },
      });
      if (Array.isArray(res.mods)) state.mods = res.mods;
      if (Array.isArray(res.conflicts)) state.conflicts = res.conflicts;
      if (Array.isArray(res.profiles)) state.profiles = res.profiles;
      syncDirtyAndProfileFromPayload(res);
      await Promise.all([loadStatus(), loadMods(), loadUgcOverlaps(), loadProfiles()]);

      const missing = Array.isArray(res.to_subscribe) ? res.to_subscribe : [];
      const postBox = $("share-post-import-box");
      const postList = $("share-post-import-list");
      if (missing.length > 0) {
        postList.innerHTML = missing
          .map((it) => {
            const steamUrl = it.steam_url || `steam://url/CommunityFilePage/${it.id}`;
            const webUrl = it.workshop_url || `https://steamcommunity.com/sharedfiles/filedetails/?id=${it.id}`;
            return `
              <div class="share-item-row">
                <span class="share-item-title">${escapeHtml(it.title || it.id)}</span>
                <div class="card-actions">
                  <button type="button" class="btn btn-sm btn-primary-soft" data-share-open-steam="${escapeHtml(steamUrl)}">在 Steam 订阅</button>
                  <button type="button" class="btn btn-sm btn-ghost" data-share-open-web="${escapeHtml(webUrl)}">网页查看</button>
                </div>
              </div>
            `;
          })
          .join("");
        postBox.classList.remove("hidden");
      } else {
        postBox.classList.add("hidden");
      }

      showToast(res.message || `已导入并应用方案「${res.profile_name || profName || "分享方案"}」，点击「应用变更」生效`, "success", 3800);
    } catch (err) {
      showToast(`导入分享码失败：${err.message}`, "error", 4500);
    } finally {
      btn.disabled = false;
    }
  }

  async function handleSavePaths(reset = false) {
    const payload = reset
      ? { steam_root: "", game_dir: "", workshop_dir: "", appdata_dir: "" }
      : {
          steam_root: $("path-steam-root").value.trim(),
          game_dir: $("path-game-dir").value.trim(),
          workshop_dir: $("path-workshop-dir").value.trim(),
          appdata_dir: $("path-appdata-dir").value.trim(),
        };

    try {
      await api("/api/paths", {
        method: "POST",
        body: payload,
      });
      showToast(reset ? "已恢复自动路径检测" : "已保存目录路径", "success");
      await refreshAll(false);
    } catch (err) {
      showToast(`保存路径失败：${err.message}`, "error");
    }
  }

  function jumpToMod(modId) {
    const matched = findModByKey(modId);
    const targetId = matched ? matched.id : modId;

    state.modFilter = "all";
    state.modSearch = "";
    $("mod-search").value = "";
    document.querySelectorAll("#mod-filters .chip").forEach((el) => {
      el.classList.toggle("active", el.dataset.filter === "all");
    });

    state.highlightModId = targetId;
    switchTab("mods");
    renderMods();

    if (matched) {
      openModDrawer(matched.id, "overview");
    }

    window.setTimeout(() => {
      const card = document.querySelector(`.mod-card[data-mod-id="${CSS.escape(targetId)}"]`);
      if (card) {
        card.scrollIntoView({ behavior: "smooth", block: "center" });
      }
      window.setTimeout(() => {
        if (state.highlightModId === targetId) {
          state.highlightModId = null;
          renderMods();
        }
      }, 2200);
    }, 60);
  }

  function jumpToDiagnosticsSection(sectionId) {
    switchTab("conflicts");
    window.setTimeout(() => {
      const sec = $(sectionId);
      if (sec) {
        sec.scrollIntoView({ behavior: "smooth", block: "start" });
      }
    }, 50);
  }

  /* ========================================================================
     Navigation & Auto-Refresh Timers
     ======================================================================== */
  function switchTab(tabName) {
    state.activeTab = tabName;
    document.querySelectorAll(".nav-item").forEach((btn) => {
      btn.classList.toggle("active", btn.dataset.tab === tabName);
    });
    document.querySelectorAll(".tab-panel").forEach((panel) => {
      panel.classList.toggle("active", panel.id === `tab-${tabName}`);
    });

    if (tabName === "workshop") {
      if (!state.wsLoadedOnce) {
        loadWorkshopBrowse(1);
      } else {
        renderWorkshopBrowser();
      }
    } else if (tabName === "conflicts") {
      loadConflicts().catch(() => {});
    } else if (tabName === "ai") {
      loadAiConfig().catch(() => {});
      loadAiLogs(true);
    } else if (tabName === "backups") {
      loadBackups().catch(() => {});
    } else if (tabName === "advanced") {
      switchSubtab(state.activeSubtab);
    }

    syncAiLogTimer();
  }

  function switchSubtab(subtabName) {
    state.activeSubtab = subtabName;
    document.querySelectorAll("#advanced-subtabs .subtab-btn").forEach((btn) => {
      btn.classList.toggle("active", btn.dataset.subtab === subtabName);
    });
    document.querySelectorAll("#tab-advanced .subtab-panel").forEach((panel) => {
      panel.classList.toggle("active", panel.id === `subtab-${subtabName}`);
    });

    if (subtabName === "profiles") {
      loadProfiles().catch(() => {});
    } else if (subtabName === "env") {
      loadStatus().catch(() => {});
      loadIngameStatus().catch(() => {});
      loadAllConfigs().catch(() => {});
      loadBepinexLog().catch(() => {});
    } else if (subtabName === "ai-adv") {
      loadAiConfig().catch(() => {});
      loadAiLogs(true);
    } else if (subtabName === "paths") {
      loadPaths().catch(() => {});
      loadRules().catch(() => {});
    }

    syncAiLogTimer();
  }

  function syncAiLogTimer() {
    if (state.aiLogTimer) {
      window.clearInterval(state.aiLogTimer);
      state.aiLogTimer = null;
    }
    const autoOn = $("chk-ai-logs-auto").checked;
    const watchingLogs =
      (state.activeTab === "ai" && state.aiLogsExpanded) ||
      (state.activeTab === "advanced" && state.activeSubtab === "ai-adv");

    if (watchingLogs && autoOn) {
      state.aiLogTimer = window.setInterval(() => {
        loadAiLogs(true);
      }, 3000);
    }
  }

  /* ========================================================================
     Event Binding (Delegated, Clean & Accessible)
     ======================================================================== */
  function bindEvents() {
    // Global Capture-Phase Image Fallback Handler (zero broken images anywhere!)
    document.addEventListener(
      "error",
      (e) => {
        const t = e.target;
        if (
          t &&
          t.tagName === "IMG" &&
          (t.classList.contains("mod-cover-img") ||
            t.classList.contains("npc-portrait-img") ||
            t.classList.contains("ws-thumb-img"))
        ) {
          t.classList.add("hidden");
          const fallback = t.parentElement && t.parentElement.querySelector(".js-img-fallback");
          if (fallback) fallback.classList.remove("hidden");
        }
      },
      true
    );

    // Preferences initialization
    try {
      state.autoBackupBeforeLaunch = window.localStorage.getItem(AUTO_BACKUP_STORAGE_KEY) === "1";
    } catch (_e) {
      state.autoBackupBeforeLaunch = false;
    }
    $("chk-auto-backup-launch").checked = state.autoBackupBeforeLaunch;
    $("chk-auto-backup-launch").addEventListener("change", async (e) => {
      state.autoBackupBeforeLaunch = Boolean(e.target.checked);
      try {
        window.localStorage.setItem(AUTO_BACKUP_STORAGE_KEY, state.autoBackupBeforeLaunch ? "1" : "0");
      } catch (_err) {}
      try {
        await api("/api/backups/prefs", {
          method: "POST",
          body: { auto_backup_on_launch: state.autoBackupBeforeLaunch },
        });
      } catch (_err) {}
      showToast(state.autoBackupBeforeLaunch ? "已开启启动前自动备份" : "已关闭启动前自动备份", "info", 2000);
    });

    // Sidebar navigation & advanced subtabs
    document.querySelectorAll(".nav-item").forEach((btn) => {
      btn.addEventListener("click", () => switchTab(btn.dataset.tab));
    });
    document.querySelectorAll("#advanced-subtabs .subtab-btn").forEach((btn) => {
      btn.addEventListener("click", () => switchSubtab(btn.dataset.subtab));
    });

    // Topbar Profile Switcher Dropdown
    $("btn-top-profile").addEventListener("click", (e) => {
      e.stopPropagation();
      $("launch-dropdown").classList.add("hidden");
      const dd = $("top-profile-dropdown");
      const open = dd.classList.toggle("hidden") === false;
      $("btn-top-profile").setAttribute("aria-expanded", String(open));
    });

    $("top-profile-list").addEventListener("click", (e) => {
      const item = e.target.closest("[data-quick-profile]");
      if (item) {
        handleApplyProfile(item.dataset.quickProfile);
      }
    });

    $("btn-top-new-profile").addEventListener("click", () => {
      $("top-profile-dropdown").classList.add("hidden");
      $("modal-profile-name-input").value = "";
      $("new-profile-modal").classList.remove("hidden");
      $("modal-profile-name-input").focus();
    });

    $("btn-top-manage-profiles").addEventListener("click", () => {
      $("top-profile-dropdown").classList.add("hidden");
      state.activeSubtab = "profiles";
      switchTab("advanced");
    });

    $("btn-top-share-code").addEventListener("click", () => {
      $("top-profile-dropdown").classList.add("hidden");
      state.activeSubtab = "profiles";
      switchTab("advanced");
      window.setTimeout(() => {
        const card = $("profile-share-card");
        if (card) card.scrollIntoView({ behavior: "smooth", block: "start" });
      }, 50);
    });

    $("btn-dismiss-interop-banner").addEventListener("click", () => {
      state.interopBannerDismissed = true;
      $("interop-rebuild-banner").classList.add("hidden");
    });

    // Quick New Profile Modal
    const closeNewProfModal = () => $("new-profile-modal").classList.add("hidden");
    $("new-profile-close").addEventListener("click", closeNewProfModal);
    $("new-profile-cancel").addEventListener("click", closeNewProfModal);
    $("new-profile-save").addEventListener("click", async () => {
      const ok = await saveProfileByName($("modal-profile-name-input").value);
      if (ok) closeNewProfModal();
    });
    $("modal-profile-name-input").addEventListener("keydown", async (e) => {
      if (e.key === "Enter") {
        const ok = await saveProfileByName($("modal-profile-name-input").value);
        if (ok) closeNewProfModal();
      }
    });

    // Topbar Status Pills, Deploy & Split Launch
    $("status-game-btn").addEventListener("click", () => {
      state.activeSubtab = "paths";
      switchTab("advanced");
    });
    $("status-ingame-btn").addEventListener("click", () => {
      state.activeSubtab = "env";
      switchTab("advanced");
    });
    $("status-gw-btn").addEventListener("click", () => switchTab("ai"));
    $("btn-top-deploy").addEventListener("click", handleDeploy);
    $("btn-top-launch").addEventListener("click", () => handleLaunchGame("steam"));

    $("btn-launch-menu").addEventListener("click", (e) => {
      e.stopPropagation();
      $("top-profile-dropdown").classList.add("hidden");
      const dd = $("launch-dropdown");
      const open = dd.classList.toggle("hidden") === false;
      $("btn-launch-menu").setAttribute("aria-expanded", String(open));
    });
    document.querySelectorAll("[data-launch-mode]").forEach((btn) => {
      btn.addEventListener("click", () => handleLaunchGame(btn.dataset.launchMode));
    });

    document.addEventListener("click", () => {
      $("launch-dropdown").classList.add("hidden");
      $("btn-launch-menu").setAttribute("aria-expanded", "false");
      $("top-profile-dropdown").classList.add("hidden");
      $("btn-top-profile").setAttribute("aria-expanded", "false");
    });

    // Dirty Launch Modal Controls
    $("launch-dirty-close").addEventListener("click", () => closeDirtyLaunchModal("cancel"));
    $("btn-dirty-cancel-launch").addEventListener("click", () => closeDirtyLaunchModal("cancel"));
    $("btn-dirty-skip-launch").addEventListener("click", () => closeDirtyLaunchModal("skip"));
    $("btn-dirty-apply-launch").addEventListener("click", () => closeDirtyLaunchModal("apply_and_launch"));

    // Hero 3-Card Shortcuts
    $("hero-card-enabled").addEventListener("click", () => {
      state.modFilter = "all";
      document.querySelectorAll("#mod-filters .chip").forEach((el) => {
        el.classList.toggle("active", el.dataset.filter === "all");
      });
      renderMods();
    });
    $("hero-card-overlaps").addEventListener("click", () => jumpToDiagnosticsSection("diag-overlaps-section"));
    $("hero-card-issues").addEventListener("click", () => jumpToDiagnosticsSection("diag-issues-section"));

    // Local .zip Import Picker + Full-Window Drag-and-Drop Overlay
    const triggerZipPicker = () => {
      $("mod-zip-input").value = "";
      $("mod-zip-input").click();
    };
    $("btn-import-mod").addEventListener("click", triggerZipPicker);
    $("sidebar-drop-trigger").addEventListener("click", triggerZipPicker);
    $("sidebar-drop-trigger").addEventListener("keydown", (e) => {
      if (e.key === "Enter" || e.key === " ") {
        e.preventDefault();
        triggerZipPicker();
      }
    });
    $("mod-zip-input").addEventListener("change", (e) => {
      const file = e.target.files && e.target.files[0];
      if (file) handleImportZipFile(file);
    });

    const hasDraggedFiles = (e) =>
      Boolean(e.dataTransfer && Array.from(e.dataTransfer.types || []).includes("Files"));

    window.addEventListener("dragenter", (e) => {
      if (!hasDraggedFiles(e)) return;
      e.preventDefault();
      state.dragDepth += 1;
      $("dropzone-overlay").classList.remove("hidden");
    });
    window.addEventListener("dragover", (e) => {
      if (!hasDraggedFiles(e)) return;
      e.preventDefault();
      e.dataTransfer.dropEffect = "copy";
    });
    window.addEventListener("dragleave", (e) => {
      if (!hasDraggedFiles(e)) return;
      e.preventDefault();
      state.dragDepth = Math.max(0, state.dragDepth - 1);
      if (state.dragDepth === 0) {
        $("dropzone-overlay").classList.add("hidden");
      }
    });
    window.addEventListener("drop", async (e) => {
      if (!hasDraggedFiles(e)) return;
      e.preventDefault();
      state.dragDepth = 0;
      $("dropzone-overlay").classList.add("hidden");
      const files = Array.from((e.dataTransfer && e.dataTransfer.files) || []);
      for (const f of files) {
        await handleImportZipFile(f);
      }
    });

    // Mods Toolbar & Filter Chips
    $("btn-rescan-mods").addEventListener("click", () => refreshAll(true));
    $("mod-filters").addEventListener("click", (e) => {
      const chip = e.target.closest(".chip");
      if (!chip) return;
      state.modFilter = chip.dataset.filter;
      document.querySelectorAll("#mod-filters .chip").forEach((el) => {
        el.classList.toggle("active", el === chip);
      });
      renderMods();
    });
    $("mod-search").addEventListener("input", (e) => {
      state.modSearch = e.target.value;
      renderMods();
    });

    // Mod Cards Delegated Events
    $("mod-list").addEventListener("change", (e) => {
      const toggle = e.target.closest(".mod-toggle-input");
      if (!toggle) return;
      handleToggleMod(toggle.dataset.modId, toggle.checked, toggle);
    });

    $("mod-list").addEventListener("click", (e) => {
      if (e.target.closest(".mod-switch-wrap")) return;

      const cfgBtn = e.target.closest(".mod-open-cfg-btn");
      if (cfgBtn) {
        openModDrawer(cfgBtn.dataset.modId, "config");
        return;
      }

      const compBtn = e.target.closest(".mod-companion-btn");
      if (compBtn) {
        handleOpenToolAction({
          action: compBtn.dataset.actKind,
          modId: compBtn.dataset.modId,
          target: compBtn.dataset.actTarget,
          url: compBtn.dataset.actUrl,
        });
        return;
      }

      const issueBtn = e.target.closest(".mod-jump-issues-btn");
      if (issueBtn) {
        jumpToDiagnosticsSection("diag-issues-section");
        return;
      }

      const ovBtn = e.target.closest(".mod-jump-overlaps-btn");
      if (ovBtn) {
        jumpToDiagnosticsSection("diag-overlaps-section");
        return;
      }

      const card = e.target.closest(".mod-card");
      if (card) {
        const mod = findModByKey(card.dataset.modId);
        const defaultTab = mod && isUgcMod(mod) && (mod.npc_items || []).length > 0 ? "npcs" : "overview";
        openModDrawer(card.dataset.modId, defaultTab);
      }
    });

    // Inspector Drawer Controls & Delegated Actions
    $("btn-close-drawer").addEventListener("click", closeDrawer);
    $("inspector-backdrop").addEventListener("click", closeDrawer);

    // v2.0 Steam Workshop Browser Controls & Detail Drawer
    $("btn-ws-refresh").addEventListener("click", () => loadWorkshopBrowse(state.wsPage));
    $("btn-ws-search").addEventListener("click", () => {
      state.wsQuery = $("ws-search-input").value.trim();
      loadWorkshopBrowse(1);
    });
    $("ws-search-input").addEventListener("keydown", (e) => {
      if (e.key === "Enter") {
        state.wsQuery = $("ws-search-input").value.trim();
        loadWorkshopBrowse(1);
      }
    });
    $("ws-category-filters").addEventListener("click", (e) => {
      const btn = e.target.closest("[data-ws-cat]");
      if (!btn) return;
      state.wsCategory = btn.dataset.wsCat;
      if (state.wsCategory === "subscribed" && state.wsLoadedOnce) {
        renderWorkshopBrowser();
      } else {
        loadWorkshopBrowse(1);
      }
    });
    $("ws-sort-filters").addEventListener("click", (e) => {
      const btn = e.target.closest("[data-ws-sort]");
      if (!btn) return;
      state.wsSort = btn.dataset.wsSort;
      loadWorkshopBrowse(1);
    });
    $("btn-ws-prev").addEventListener("click", () => {
      if (state.wsPage > 1) loadWorkshopBrowse(state.wsPage - 1);
    });
    $("btn-ws-next").addEventListener("click", () => {
      if (state.wsPage < state.wsTotalPages) loadWorkshopBrowse(state.wsPage + 1);
    });

    $("ws-items-grid").addEventListener("change", (e) => {
      const toggle = e.target.closest(".ws-local-toggle");
      if (!toggle) return;
      handleToggleMod(toggle.dataset.modId, toggle.checked, toggle);
    });
    $("ws-items-grid").addEventListener("click", (e) => {
      if (e.target.closest(".ws-switch-stop")) return;
      const retryBtn = e.target.closest("[data-ws-retry]");
      if (retryBtn) {
        loadWorkshopBrowse(state.wsPage);
        return;
      }
      const subBtn = e.target.closest(".ws-subscribe-btn");
      if (subBtn) {
        handleOpenToolAction({
          action: "open_workshop",
          url: subBtn.dataset.steamUrl,
        });
        return;
      }
      const card = e.target.closest(".ws-card");
      if (card && card.dataset.wsFileId) {
        openWorkshopDetailDrawer(card.dataset.wsFileId);
      }
    });

    $("btn-close-ws-drawer").addEventListener("click", closeWorkshopDrawer);
    $("ws-detail-backdrop").addEventListener("click", closeWorkshopDrawer);
    $("ws-drawer-actions").addEventListener("change", (e) => {
      const toggle = e.target.closest("[data-ws-drawer-toggle]");
      if (!toggle) return;
      handleToggleMod(toggle.dataset.wsDrawerToggle, toggle.checked, toggle);
    });
    $("ws-drawer-actions").addEventListener("click", (e) => {
      const subBtn = e.target.closest("[data-ws-subscribe-url]");
      if (subBtn) {
        handleOpenToolAction({
          action: "open_workshop",
          url: subBtn.dataset.wsSubscribeUrl,
        });
        return;
      }
      const jumpBtn = e.target.closest("[data-ws-jump-local]");
      if (jumpBtn) {
        const targetModId = jumpBtn.dataset.wsJumpLocal;
        closeWorkshopDrawer();
        jumpToMod(targetModId);
      }
    });

    $("drawer-tabs").addEventListener("click", (e) => {
      const tabBtn = e.target.closest(".drawer-tab");
      if (!tabBtn) return;
      switchDrawerTab(tabBtn.dataset.dtab);
    });

    $("drawer-quick-actions").addEventListener("click", (e) => {
      const delBtn = e.target.closest("[data-delete-local-mod]");
      if (delBtn) {
        handleDeleteLocalMod(delBtn.dataset.deleteLocalMod);
        return;
      }
      const toolBtn = e.target.closest(".drawer-tool-btn");
      if (toolBtn) {
        handleOpenToolAction({
          action: toolBtn.dataset.toolAction,
          modId: toolBtn.dataset.modId,
          target: toolBtn.dataset.target,
          url: toolBtn.dataset.url,
        });
      }
    });

    $("dpanel-overview").addEventListener("click", (e) => {
      const openDirBtn = e.target.closest("[data-overview-open-folder]");
      if (openDirBtn) {
        handleOpenToolAction({
          action: "open_folder",
          modId: openDirBtn.dataset.modId || "",
          target: openDirBtn.dataset.overviewOpenFolder,
        });
        return;
      }
      const copyPwdBtn = e.target.closest("[data-copy-archive-pwd]");
      if (copyPwdBtn) {
        copyText(copyPwdBtn.dataset.copyArchivePwd, "解压密码");
        return;
      }
      const copyBtn = e.target.closest("[data-copy-path]");
      if (copyBtn) {
        copyText(copyBtn.dataset.copyPath, "源目录路径");
      }
    });

    // Visual .cfg Editor Delegated Controls
    $("dpanel-config").addEventListener("input", (e) => {
      const el = e.target;
      const kind = el.dataset.cfgInput;
      if (!kind || kind === "switch") return;

      const sec = el.dataset.sec;
      const key = el.dataset.key;
      if (kind === "range-slider") {
        const numPeer = el.parentElement.querySelector('[data-cfg-input="range-num"]');
        if (numPeer) numPeer.value = el.value;
      } else if (kind === "range-num") {
        const sliderPeer = el.parentElement.querySelector('[data-cfg-input="range-slider"]');
        if (sliderPeer) sliderPeer.value = el.value;
      }
      updateCfgDraftValue(sec, key, el.value);
    });

    $("dpanel-config").addEventListener("change", (e) => {
      const el = e.target;
      if (el.dataset.cfgInput === "switch") {
        updateCfgDraftValue(el.dataset.sec, el.dataset.key, el.checked ? "true" : "false");
      } else if (el.dataset.cfgInput === "select") {
        updateCfgDraftValue(el.dataset.sec, el.dataset.key, el.value);
      } else if (el.dataset.cfgInput === "multi_select") {
        const group = el.closest("[data-cfg-multigroup]");
        if (group) {
          const picked = Array.from(group.querySelectorAll('input[type="checkbox"]:checked')).map((c) => c.value);
          updateCfgDraftValue(el.dataset.sec, el.dataset.key, picked.join(", "));
        }
      }
    });

    $("dpanel-config").addEventListener("click", (e) => {
      const saveBtn = e.target.closest("[data-cfg-save-btn]");
      if (saveBtn) {
        saveCurrentCfgChanges();
        return;
      }

      const toggleFocusBtn = e.target.closest("[data-cfg-toggle-focus-filter]");
      if (toggleFocusBtn && state.cfgFocus) {
        state.cfgFocus.focusedOnly = !state.cfgFocus.focusedOnly;
        renderCfgEditorDom(state.drawerModId);
        return;
      }

      const quickHkBtn = e.target.closest("[data-cfg-quick-hotkey]");
      if (quickHkBtn) {
        const nextVal = quickHkBtn.dataset.cfgQuickHotkey;
        updateCfgDraftValue(quickHkBtn.dataset.sec, quickHkBtn.dataset.key, nextVal);
        saveCurrentCfgChanges();
        return;
      }

      const resetBtn = e.target.closest("[data-cfg-reset]");
      if (resetBtn) {
        updateCfgDraftValue(resetBtn.dataset.sec, resetBtn.dataset.key, resetBtn.dataset.default);
        renderCfgEditorDom(state.drawerModId);
        return;
      }

      const clearHkBtn = e.target.closest("[data-cfg-hotkey-clear]");
      if (clearHkBtn) {
        updateCfgDraftValue(clearHkBtn.dataset.sec, clearHkBtn.dataset.key, "None");
        renderCfgEditorDom(state.drawerModId);
        return;
      }

      const hkBtn = e.target.closest("[data-cfg-hotkey-btn]");
      if (hkBtn && !hkBtn.disabled) {
        cleanupHotkeyListener();
        const prevText = hkBtn.textContent;
        const isShortcut = hkBtn.dataset.shortcutMode === "1";
        hkBtn.classList.add("is-listening");
        hkBtn.textContent = "请按下快捷键（Esc 取消）...";

        const onKeyDown = (ev) => {
          ev.preventDefault();
          ev.stopPropagation();
          if (ev.key === "Escape") {
            cleanup();
            hkBtn.textContent = prevText;
            return;
          }
          const formatted = formatKeyEventToBepInEx(ev, isShortcut);
          if (!formatted) return;
          cleanup();
          hkBtn.textContent = formatted;
          updateCfgDraftValue(hkBtn.dataset.sec, hkBtn.dataset.key, formatted);
        };

        const cleanup = () => {
          hkBtn.classList.remove("is-listening");
          window.removeEventListener("keydown", onKeyDown, true);
          state.activeHotkeyCaptureCleanup = null;
        };

        state.activeHotkeyCaptureCleanup = cleanup;
        window.addEventListener("keydown", onKeyDown, true);
      }
    });

    $("dpanel-npcs").addEventListener("click", (e) => {
      const winBtn = e.target.closest("[data-set-npc-winner]");
      if (winBtn) {
        handleSetUgcWinner(winBtn.dataset.targetKey, winBtn.dataset.setNpcWinner);
      }
    });

    // Diagnostics & Visual Overlap Resolver Events
    $("btn-refresh-conflicts").addEventListener("click", async () => {
      try {
        await Promise.all([loadStatus(), loadConflicts()]);
        showToast("已完成诊断检测", "info", 2000);
      } catch (err) {
        showToast(`检测失败：${err.message}`, "error");
      }
    });

    $("conflicts-container").addEventListener("click", (e) => {
      const jumpChip = e.target.closest(".mod-jump-chip");
      if (jumpChip) {
        jumpToMod(jumpChip.dataset.jumpMod);
        return;
      }

      const fixBtn = e.target.closest("[data-autofix-btn]");
      if (fixBtn) {
        let params = {};
        try {
          params = JSON.parse(fixBtn.dataset.fixParams || "{}");
        } catch (_err) {}
        handleAutoFixConflict(
          fixBtn.dataset.conflictId,
          fixBtn.dataset.fixId,
          fixBtn.dataset.fixKind,
          params
        );
        return;
      }

      const fbBtn = e.target.closest("[data-fallback-conflict-act]");
      if (fbBtn) {
        const act = fbBtn.dataset.fallbackConflictAct;
        if (act === "clean_interop") handleCleanInterop();
        else if (act === "sync_gateway") saveAiSettings({ syncToGateway: true });
      }
    });

    $("ugc-priority-list").addEventListener("click", (e) => {
      const moveBtn = e.target.closest("[data-prio-move]");
      if (!moveBtn || moveBtn.disabled) return;
      handleMoveUgcPriority(Number(moveBtn.dataset.idx), moveBtn.dataset.prioMove);
    });

    $("ugc-overlaps-list").addEventListener("click", (e) => {
      const pickBtn = e.target.closest("[data-pick-winner-mod]");
      if (pickBtn) {
        handleSetUgcWinner(pickBtn.dataset.targetKey, pickBtn.dataset.pickWinnerMod);
        return;
      }
      const resetBtn = e.target.closest("[data-reset-winner-target]");
      if (resetBtn) {
        handleSetUgcWinner(resetBtn.dataset.resetWinnerTarget, null);
      }
    });

    // AI Gateway Section
    $("btn-refresh-ai").addEventListener("click", async () => {
      await Promise.all([loadStatus(), loadAiConfig(), loadAiLogs(true)]);
      showToast("已刷新网关状态", "info", 1800);
    });
    $("gw-toggle-switch").addEventListener("change", (e) => {
      handleGatewayAction(e.target.checked ? "start" : "stop");
    });
    $("btn-copy-gateway-url").addEventListener("click", () => {
      copyText($("gw-local-url").textContent.trim(), "网关地址");
    });
    $("btn-gw-test").addEventListener("click", handleTestAiConnection);

    $("ai-settings-model").addEventListener("change", (e) => {
      $("custom-model-wrap").classList.toggle("hidden", e.target.value !== "__custom__");
      updateAiThinkingProviderUi();
    });
    $("ai-settings-model-custom").addEventListener("input", updateAiThinkingProviderUi);
    $("ai-settings-url").addEventListener("input", updateAiThinkingProviderUi);
    $("ai-disable-thinking").addEventListener("change", (e) => {
      $("ainpc-disable-thinking").checked = Boolean(e.target.checked);
    });
    $("ainpc-disable-thinking").addEventListener("change", (e) => {
      $("ai-disable-thinking").checked = Boolean(e.target.checked);
    });
    $("btn-fix-sync-gateway").addEventListener("click", () => saveAiSettings({ syncToGateway: true }));
    $("btn-save-settings-json").addEventListener("click", () => saveAiSettings({ syncToGateway: false }));
    $("btn-goto-ai-advanced").addEventListener("click", () => {
      state.activeSubtab = "ai-adv";
      switchTab("advanced");
    });

    $("btn-toggle-ai-logs").addEventListener("click", () => {
      state.aiLogsExpanded = !state.aiLogsExpanded;
      $("btn-toggle-ai-logs").setAttribute("aria-expanded", String(state.aiLogsExpanded));
      $("ai-logs-body").classList.toggle("hidden", !state.aiLogsExpanded);
      if (state.aiLogsExpanded) loadAiLogs(true);
      syncAiLogTimer();
    });
    $("chk-ai-logs-auto").addEventListener("change", syncAiLogTimer);
    $("btn-refresh-ai-logs").addEventListener("click", () => loadAiLogs(false));
    $("btn-clear-ai-logs").addEventListener("click", handleClearAiLogs);

    // Save Backups Section
    $("btn-create-backup").addEventListener("click", handleCreateBackup);
    $("backup-note-input").addEventListener("keydown", (e) => {
      if (e.key === "Enter") handleCreateBackup();
    });
    $("btn-refresh-backups").addEventListener("click", async () => {
      await loadBackups();
      showToast("备份列表已刷新", "info", 1800);
    });
    $("btn-open-save-dir").addEventListener("click", () => {
      const appdata = (state.paths && (state.paths.appdata_dir || (state.paths.paths && state.paths.paths.appdata_dir))) || $("path-appdata-dir").value.trim();
      handleOpenToolAction({ action: "open_folder", target: appdata });
    });
    $("backups-list").addEventListener("click", (e) => {
      const resBtn = e.target.closest("[data-restore-backup]");
      if (resBtn) {
        handleRestoreBackup(resBtn.dataset.restoreBackup);
        return;
      }
      const delBtn = e.target.closest("[data-delete-backup]");
      if (delBtn) {
        handleDeleteBackup(delBtn.dataset.deleteBackup);
      }
    });

    // Advanced -> Profiles
    $("btn-save-profile").addEventListener("click", async () => {
      const inp = $("profile-name-input");
      const ok = await saveProfileByName(inp.value);
      if (ok) inp.value = "";
    });
    $("profile-name-input").addEventListener("keydown", async (e) => {
      if (e.key === "Enter") {
        const inp = $("profile-name-input");
        const ok = await saveProfileByName(inp.value);
        if (ok) inp.value = "";
      }
    });
    $("profiles-list").addEventListener("click", (e) => {
      const applyBtn = e.target.closest(".profile-apply-btn");
      if (applyBtn) {
        handleApplyProfile(applyBtn.dataset.profile);
        return;
      }
      const delBtn = e.target.closest(".profile-delete-btn");
      if (delBtn) {
        handleDeleteProfile(delBtn.dataset.profile);
      }
    });

    // v1.2.0 Profile Share Code Actions
    $("btn-share-export").addEventListener("click", handleExportShareCode);
    $("btn-share-copy").addEventListener("click", () => {
      const code = $("share-export-textarea").value.trim();
      if (code) copyText(code, "方案分享码");
    });
    $("btn-share-decode").addEventListener("click", handleDecodeShareCode);
    $("btn-share-clear").addEventListener("click", () => {
      $("share-import-input").value = "";
      $("share-preflight-box").classList.add("hidden");
      $("share-post-import-box").classList.add("hidden");
      state.shareDecodedData = null;
    });
    $("btn-share-import").addEventListener("click", handleImportShareCode);

    const handleShareLinkClicks = (e) => {
      const steamBtn = e.target.closest("[data-share-open-steam]");
      if (steamBtn) {
        handleOpenToolAction({ action: "open_workshop", url: steamBtn.dataset.shareOpenSteam });
        return;
      }
      const webBtn = e.target.closest("[data-share-open-web]");
      if (webBtn) {
        const u = String(webBtn.dataset.shareOpenWeb || "").trim();
        if (/^https:\/\/steamcommunity\.com\/sharedfiles\/filedetails\/\?id=\d+$/.test(u)) {
          window.open(u, "_blank", "noopener,noreferrer");
        }
      }
    };
    $("share-preflight-lists").addEventListener("click", handleShareLinkClicks);
    $("share-post-import-list").addEventListener("click", handleShareLinkClicks);

    // Advanced -> Environment, In-Game Panel, All .cfg Browser & Logs
    $("ingame-ui-toggle").addEventListener("change", (e) => {
      handleToggleIngameUi(e.target.checked, e.target);
    });
    $("btn-edit-ingame-cfg").addEventListener("click", () => {
      const ig = resolveIngameBridgeInfo();
      openStandaloneCfgDrawer(ig.cfgFile || "com.fanchen.modmanager.ingame.cfg", "游戏内面板");
    });
    $("btn-uninstall-ingame-ui").addEventListener("click", handleUninstallIngameUi);
    $("btn-clean-interop").addEventListener("click", handleCleanInterop);
    $("btn-rescue-vanilla").addEventListener("click", handleRescueVanilla);
    $("btn-env-rescan").addEventListener("click", () => refreshAll(true));
    $("btn-refresh-cfg-browser").addEventListener("click", () => loadAllConfigs());
    $("all-cfg-list").addEventListener("click", (e) => {
      const btn = e.target.closest("[data-open-global-cfg]");
      if (!btn) return;
      const modId = btn.dataset.cfgModId;
      if (modId && findModByKey(modId)) {
        openModDrawer(modId, "config");
      } else {
        openStandaloneCfgDrawer(btn.dataset.openGlobalCfg, btn.dataset.cfgOwner || "全局配置");
      }
    });
    $("btn-refresh-bepinex-log").addEventListener("click", async () => {
      try {
        await loadBepinexLog();
        showToast("已刷新运行日志", "info", 1800);
      } catch (err) {
        showToast(`读取日志失败：${err.message}`, "error");
      }
    });

    // Advanced -> AI Advanced
    $("gw-preset").addEventListener("change", (e) => {
      if (e.target.value !== "custom") {
        $("gw-upstream-url").value = e.target.value;
      }
      updateAiThinkingProviderUi();
    });
    $("gw-upstream-url").addEventListener("input", updateAiThinkingProviderUi);
    $("btn-gw-start").addEventListener("click", () => handleGatewayAction("start"));
    $("btn-gw-restart").addEventListener("click", () => handleGatewayAction("restart"));
    $("btn-gw-stop").addEventListener("click", () => handleGatewayAction("stop"));
    $("btn-save-ainpc").addEventListener("click", saveAinpcCustom);
    $("btn-adv-refresh-ai-logs").addEventListener("click", () => loadAiLogs(false));
    $("btn-adv-clear-ai-logs").addEventListener("click", handleClearAiLogs);

    // Advanced -> Paths & Quick Folder Openers
    $("btn-save-paths").addEventListener("click", () => handleSavePaths(false));
    $("btn-reset-paths").addEventListener("click", () => handleSavePaths(true));
    $("btn-open-game-dir").addEventListener("click", () => {
      handleOpenToolAction({ action: "open_folder", target: $("path-game-dir").value.trim() });
    });
    $("btn-open-workshop-dir").addEventListener("click", () => {
      handleOpenToolAction({ action: "open_folder", target: $("path-workshop-dir").value.trim() });
    });
    $("btn-open-appdata-dir").addEventListener("click", () => {
      handleOpenToolAction({ action: "open_folder", target: $("path-appdata-dir").value.trim() });
    });

    // Standard Confirmation Modal & Escape Key Handling
    $("modal-close").addEventListener("click", () => closeModal(false));
    $("modal-cancel").addEventListener("click", () => closeModal(false));
    $("modal-confirm").addEventListener("click", () => closeModal(true));
    $("confirm-modal").addEventListener("click", (e) => {
      if (e.target === $("confirm-modal")) closeModal(false);
    });
    $("new-profile-modal").addEventListener("click", (e) => {
      if (e.target === $("new-profile-modal")) closeNewProfModal();
    });
    $("launch-dirty-modal").addEventListener("click", (e) => {
      if (e.target === $("launch-dirty-modal")) closeDirtyLaunchModal("cancel");
    });

    document.addEventListener("keydown", (e) => {
      if (e.key !== "Escape") return;
      if (!$("confirm-modal").classList.contains("hidden")) {
        closeModal(false);
      } else if (!$("launch-dirty-modal").classList.contains("hidden")) {
        closeDirtyLaunchModal("cancel");
      } else if (!$("new-profile-modal").classList.contains("hidden")) {
        closeNewProfModal();
      } else if (state.wsDrawerOpen) {
        closeWorkshopDrawer();
      } else if (state.drawerOpen && !state.activeHotkeyCaptureCleanup) {
        closeDrawer();
      }
    });
  }

  /* ========================================================================
     Bootstrap
     ======================================================================== */
  document.addEventListener("DOMContentLoaded", () => {
    bindEvents();
    refreshAll(false);
  });
})();

// Kick and TikTok support for NativeChat.
// The WPF host connects to Kick and TikTok and forwards each message here as a
// "platformMessage" web message. This file turns it into a Chat.write() call so
// it is rendered, filtered and faded exactly like a Twitch message.

const PlatformChat = (function () {
  const icons = {
    kick:
      '<svg viewBox="0 0 24 24" aria-label="Kick"><rect width="24" height="24" rx="5" fill="#53FC18"/>' +
      '<path d="M6 5h4v4h2V7h2V5h4v6h-2v2h2v6h-4v-2h-2v-2h-2v4H6z" fill="#000"/></svg>',
    tiktok:
      '<svg viewBox="0 0 24 24" aria-label="TikTok"><rect width="24" height="24" rx="5" fill="#000"/>' +
      '<path d="M16.6 5.8A3.9 3.9 0 0 1 15.7 3h-2.9v11.4a2.4 2.4 0 1 1-1.7-2.3V9.2a5.3 5.3 0 1 0 4.6 5.2V8.7a6.7 6.7 0 0 0 3.9 1.2V7a3.9 3.9 0 0 1-3-1.2z" fill="#fff"/>' +
      '<path d="M16.6 5.8A3.9 3.9 0 0 1 15.7 3h-0.9a3.9 3.9 0 0 0 1.8 2.8zM11.1 12.1v-.9a5.3 5.3 0 0 0-4.4 8.1 5.3 5.3 0 0 1 4.4-7.2z" fill="#25F4EE"/></svg>',
    youtube:
      '<svg viewBox="0 0 24 24" aria-label="YouTube"><rect width="24" height="24" rx="5" fill="#FF0000"/>' +
      '<path d="M9.5 7.5v9l7.5-4.5z" fill="#fff"/></svg>',
  };

  function escapeAttr(value) {
    return String(value)
      .replace(/&/g, "&amp;")
      .replace(/"/g, "&quot;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;");
  }

  function escapeText(value) {
    return String(value)
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;");
  }

  function isSafeImageUrl(url) {
    return (
      typeof url === "string" &&
      (/^https:\/\//i.test(url) || /^data:image\/(png|webp|gif|jpeg);base64,[A-Za-z0-9+/=]+$/.test(url))
    );
  }

  // Replace words that match the loaded 7TV/BTTV/FFZ emotes (global + channel).
  function replaceKnownEmotes(escapedText) {
    const emotes = (window.Chat && Chat.info && Chat.info.emotes) || {};
    return escapedText
      .split(/(\s+)/)
      .map((word) => {
        const emote = emotes[word];
        if (!emote || !isSafeImageUrl(emote.image)) return word;
        const cls = emote.upscale ? "emote upscale" : "emote";
        const zw = emote.zeroWidth ? ' data-zw="true"' : "";
        return `<img class="${cls}"${zw} src="${escapeAttr(emote.image)}"/>`;
      })
      .join("");
  }

  function renderRuns(runs) {
    let html = "";
    runs.forEach((run) => {
      if (run && run.emoji && run.emoji.image && run.emoji.image[0]) {
        const url = run.emoji.image[0].url;
        if (isSafeImageUrl(url)) {
          html += `<img class="emote" src="${escapeAttr(url)}">`;
        }
      } else if (run && typeof run.text === "string") {
        html += replaceKnownEmotes(escapeText(run.text));
      }
    });
    return html.trim();
  }

  function serviceIcon(service) {
    const svg = icons[service];
    if (!svg) return "";
    return `<span class="platform-icon platform-${service}">${svg}</span>`;
  }

  // Maps the host payload to the "info" object Chat.write() expects.
  function receive(msg) {
    if (!msg || !msg.platform || !msg.user) return;

    if (msg.kind === "delete") {
      Chat.clearMessage(String(msg.id));
      return;
    }

    const runs = Array.isArray(msg.runs) ? msg.runs.slice() : [];
    if (msg.kind === "gift") runs.unshift({ text: "🎁 " });

    const info = {
      "badge-info": true,
      badges: "",
      color: typeof msg.color === "string" && msg.color ? msg.color : true,
      "display-name": escapeText(msg.user),
      emotes: true,
      "first-msg": "0",
      flags: true,
      id: String(msg.id || Date.now()),
      mod: msg.isMod ? 1 : 0,
      "returning-chatter": "0",
      "room-id": msg.platform,
      subscriber: "0",
      "tmi-sent-ts": Date.now(),
      turbo: "0",
      "user-id": `${msg.platform}:${msg.userId || msg.user}`,
      "user-type": true,
      runs: runs,
    };

    const plainText = runs.map((r) => (typeof r.text === "string" ? r.text : "")).join("");
    // Nick is namespaced per platform so colors / blocklist do not collide with Twitch users.
    Chat.write(msg.user, info, plainText, msg.platform);
  }

  function status(payload) {
    if (!payload) return;
    const name = payload.platform === "kick" ? "Kick" : payload.platform === "tiktok" ? "TikTok" : payload.platform;
    console.log(`[${name}] ${payload.state}${payload.detail ? ": " + payload.detail : ""}`);
    if (typeof SendInfoText === "function" && payload.notify) {
      SendInfoText(escapeText(`${name}: ${payload.detail || payload.state}`));
    }
  }

  // Small inline icon styling (kept here so no CSS file has to change).
  const style = document.createElement("style");
  style.textContent =
    ".platform-icon{display:inline-block;width:1em;height:1em;margin-right:0.25em;vertical-align:-0.12em}" +
    ".platform-icon svg{width:100%;height:100%;display:block}" +
    // TikTok events (joins, likes, shares, follows, notices): shown like TikTok, a bit dimmer.
    '.chat_line[data-id^="tt-ev-"]{opacity:0.75}' +
    '.chat_line[data-id^="tt-ev-"] .message{font-style:italic}' +
    // Live counters: big, bold and high-contrast so the streamer can read them at a glance.
    "#platform-stats{position:fixed;top:6px;left:50%;transform:translateX(-50%);z-index:50;" +
    "display:flex;gap:8px;pointer-events:none}" +
    ".platform-stats-row{display:inline-flex;align-items:center;gap:14px;padding:6px 14px;" +
    "border-radius:14px;background:rgba(0,0,0,0.85);border:2px solid #FE2C55;" +
    "box-shadow:0 0 0 2px rgba(37,244,238,0.55),0 4px 14px rgba(0,0,0,0.6);" +
    "color:#fff;white-space:nowrap;font-size:1.15em;font-weight:800;line-height:1.2;" +
    "text-shadow:0 1px 2px #000}" +
    ".platform-stats-row .platform-icon{margin-right:0;width:1.2em;height:1.2em}" +
    ".platform-stat{display:inline-flex;align-items:center;gap:6px}" +
    ".platform-stat-icon{font-size:1.1em}" +
    ".platform-stat-viewers .platform-stat-value{color:#25F4EE}" +
    ".platform-stat-likes .platform-stat-value{color:#FE2C55}" +
    // Keep chat lines out from under the bar: older lines are cut at its bottom edge.
    // Lines stack from the bottom; when the chat is full the OLDEST lines are cut at the
    // bar's bottom edge, so new messages always stay visible.
    "body.has-platform-stats #chat_container{max-height:calc((100vh - 52px) / var(--scale, 1));" +
    "display:flex;flex-direction:column;justify-content:flex-end}" +
    "body.has-platform-stats #chat_container > .chat_line{flex-shrink:0}";
  (document.head || document.documentElement).appendChild(style);

  // Live counters (viewers, likes) shown in a small bar at the top of the overlay.
  function stats(payload) {
    if (!payload || !payload.platform) return;
    let bar = document.getElementById("platform-stats");
    if (!bar) {
      bar = document.createElement("div");
      bar.id = "platform-stats";
      document.body.appendChild(bar);
      document.body.classList.add("has-platform-stats");
    }
    const id = "platform-stats-" + payload.platform.replace(/[^a-z]/g, "");
    let row = document.getElementById(id);
    if (!row) {
      row = document.createElement("span");
      row.id = id;
      row.className = "platform-stats-row";
      bar.appendChild(row);
    }
    const viewers = escapeText(payload.viewers || "");
    const likes = escapeText(payload.likes || "");
    row.innerHTML =
      serviceIcon(payload.platform) +
      (viewers
        ? `<span class="platform-stat platform-stat-viewers" title="Espectadores"><span class="platform-stat-icon">👁</span><span class="platform-stat-value">${viewers}</span></span>`
        : "") +
      (likes
        ? `<span class="platform-stat platform-stat-likes" title="Curtidas"><span class="platform-stat-icon">❤️</span><span class="platform-stat-value">${likes}</span></span>`
        : "");
  }

  return { receive, status, stats, renderRuns, serviceIcon };
})();

window.PlatformChat = PlatformChat;

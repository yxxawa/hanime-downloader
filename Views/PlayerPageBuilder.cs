using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Hanime1Downloader.CSharp.Views;

public static class PlayerPageBuilder
{
    public static bool IsHls(string? type, string? url)
    {
        return (!string.IsNullOrWhiteSpace(type) && type.Contains("m3u8", StringComparison.OrdinalIgnoreCase)) ||
               (!string.IsNullOrWhiteSpace(url) && Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
                uri.AbsolutePath.EndsWith(".m3u8", StringComparison.OrdinalIgnoreCase));
    }

    public static string Build(string title, string videoUrl, string type, double? restoredPosition = null, double? restoredVolume = null, bool allowFullscreen = true)
    {
        var encodedUrl = JsonSerializer.Serialize(videoUrl);
        var encodedTitle = JsonSerializer.Serialize(string.IsNullOrWhiteSpace(title) ? "播放" : title);
        var isHls = IsHls(type, videoUrl);
        var mimeType = isHls ? "application/vnd.apple.mpegurl" : "video/mp4";
        var hlsPlayer = BuildPlayerScript(isHls, encodedUrl, mimeType);
        var restoredPosLiteral = restoredPosition is > 3
            ? restoredPosition.Value.ToString(CultureInfo.InvariantCulture)
            : "0";
        var restoredVolLiteral = restoredVolume is double vol && vol >= 0
            ? Math.Clamp(vol, 0, 1).ToString(CultureInfo.InvariantCulture)
            : "null";

        var html = new StringBuilder(16384);
        html.AppendLine("<!doctype html>");
        html.AppendLine("<html lang=\"zh-CN\"><head>");
        html.AppendLine("<meta charset=\"utf-8\" />");
        html.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />");
        html.Append("<title>").Append(System.Net.WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "播放" : title)).AppendLine("</title>");
        html.AppendLine("""
<style>
  :root {
    --accent: #0A84FF;
    --accent-soft: rgba(10, 132, 255, 0.28);
    --glass-bg: rgba(24, 24, 27, 0.72);
    --glass-border: rgba(255, 255, 255, 0.14);
    --text-primary: #F5F5F7;
    --text-secondary: rgba(235, 235, 245, 0.68);
    --text-muted: rgba(235, 235, 245, 0.44);
  }
  * { box-sizing: border-box; user-select: none; -webkit-user-select: none; }
  html, body {
    margin: 0; padding: 0; width: 100%; height: 100%;
    background: #000; overflow: hidden;
    font-family: "Segoe UI Variable Text", "Microsoft YaHei UI", -apple-system, BlinkMacSystemFont, sans-serif;
    color: var(--text-primary);
    -webkit-font-smoothing: antialiased;
  }
  .stage {
    position: relative; width: 100%; height: 100%;
    background: #000; overflow: hidden;
    display: flex; align-items: center; justify-content: center;
  }
  .stage.idle { cursor: none; }
  video {
    width: 100%; height: 100%;
    background: #000; object-fit: contain;
    outline: none; display: block;
  }

  /* Subtle bottom cinema vignette when controls are visible */
  .vignette {
    position: absolute; left: 0; right: 0; bottom: 0; height: 150px;
    background: linear-gradient(to top, rgba(0,0,0,0.62) 0%, rgba(0,0,0,0.18) 55%, rgba(0,0,0,0) 100%);
    pointer-events: none;
    opacity: 1; transition: opacity 0.28s ease;
  }
  .stage.idle .vignette { opacity: 0; }

  /* Center loading spinner */
  .spinner {
    position: absolute; width: 42px; height: 42px; border-radius: 50%;
    background: rgba(24, 24, 27, 0.65);
    backdrop-filter: blur(18px);
    border: 1px solid rgba(255,255,255,0.12);
    display: flex; align-items: center; justify-content: center;
    opacity: 0; pointer-events: none;
    transition: opacity 0.2s ease;
  }
  .spinner.show { opacity: 1; }
  .spinner::after {
    content: ""; width: 20px; height: 20px; border-radius: 50%;
    border: 2px solid rgba(255,255,255,0.18);
    border-top-color: #F5F5F7;
    animation: spin 0.75s linear infinite;
  }
  @keyframes spin { to { transform: rotate(360deg); } }

  /* Center large play indicator when paused / autoplay blocked */
  .center-play {
    position: absolute; width: 62px; height: 62px; border-radius: 50%;
    background: rgba(28, 28, 30, 0.68);
    backdrop-filter: blur(22px) saturate(160%);
    border: 1px solid rgba(255, 255, 255, 0.16);
    box-shadow: 0 12px 32px rgba(0, 0, 0, 0.45);
    display: flex; align-items: center; justify-content: center;
    cursor: pointer; color: #fff;
    opacity: 0; transform: scale(0.9); pointer-events: none;
    transition: opacity 0.2s ease, transform 0.2s ease, background 0.16s ease;
  }
  .center-play.show { opacity: 1; transform: scale(1); pointer-events: auto; }
  .center-play:hover { background: rgba(44, 44, 48, 0.82); transform: scale(1.04); }
  .center-play svg { width: 24px; height: 24px; margin-left: 3px; fill: currentColor; }

  /* Subtle top-center macOS HUD toast */
  .hud {
    position: absolute; top: 18px; left: 50%; transform: translateX(-50%) translateY(-6px);
    padding: 6px 14px; border-radius: 999px;
    background: rgba(24, 24, 27, 0.76);
    backdrop-filter: blur(20px) saturate(170%);
    border: 1px solid rgba(255, 255, 255, 0.14);
    box-shadow: 0 8px 24px rgba(0, 0, 0, 0.38);
    font-size: 12px; font-weight: 500; letter-spacing: 0.01em;
    color: var(--text-primary);
    opacity: 0; pointer-events: none;
    transition: opacity 0.18s ease, transform 0.18s ease;
    font-variant-numeric: tabular-nums;
  }
  .hud.show { opacity: 1; transform: translateX(-50%) translateY(0); }

  /* Visible frosted error banner on playback failure */
  .error-banner {
    position: absolute; top: 50%; left: 50%; transform: translate(-50%, -50%);
    max-width: min(460px, calc(100% - 48px));
    padding: 12px 18px; border-radius: 12px;
    background: rgba(34, 18, 20, 0.88);
    backdrop-filter: blur(22px) saturate(160%);
    border: 1px solid rgba(255, 69, 58, 0.45);
    box-shadow: 0 12px 32px rgba(0, 0, 0, 0.55);
    color: #FFE5E5; font-size: 13px; line-height: 1.5; text-align: center;
    opacity: 0; pointer-events: none; transition: opacity 0.2s ease;
    z-index: 12;
  }
  .error-banner.show { opacity: 1; }

  /* Floating macOS QuickTime / IINA Frosted Glass Control Pill */
  .dock {
    position: absolute; left: 50%; bottom: 20px;
    transform: translateX(-50%) translateY(0);
    width: min(760px, calc(100% - 36px));
    padding: 10px 14px 10px 14px;
    border-radius: 15px;
    background: var(--glass-bg);
    backdrop-filter: blur(28px) saturate(185%);
    -webkit-backdrop-filter: blur(28px) saturate(185%);
    border: 1px solid var(--glass-border);
    box-shadow: 0 14px 40px rgba(0, 0, 0, 0.48), inset 0 1px 0 rgba(255, 255, 255, 0.09);
    opacity: 1;
    transition: opacity 0.25s cubic-bezier(0.22, 1, 0.36, 1), transform 0.25s cubic-bezier(0.22, 1, 0.36, 1);
    z-index: 10;
  }
  .stage.idle .dock {
    opacity: 0;
    transform: translateX(-50%) translateY(10px);
    pointer-events: none;
  }

  /* Precision Timeline Scrubber */
  .scrubber-wrap {
    position: relative; height: 18px;
    display: flex; align-items: center;
    cursor: pointer; touch-action: none;
    margin-bottom: 5px;
  }
  .scrubber-track {
    position: relative; width: 100%; height: 4px;
    border-radius: 999px;
    background: rgba(255, 255, 255, 0.18);
    overflow: visible;
    transition: height 0.14s ease;
  }
  .scrubber-wrap:hover .scrubber-track,
  .scrubber-wrap.dragging .scrubber-track { height: 6px; }
  .scrubber-buffer {
    position: absolute; left: 0; top: 0; bottom: 0; width: 0%;
    border-radius: 999px;
    background: rgba(255, 255, 255, 0.24);
    pointer-events: none;
  }
  .scrubber-fill {
    position: absolute; left: 0; top: 0; bottom: 0; width: 0%;
    border-radius: 999px;
    background: linear-gradient(90deg, #0A84FF 0%, #389BFF 100%);
    pointer-events: none;
  }
  .scrubber-thumb {
    position: absolute; top: 50%; left: 0%;
    width: 12px; height: 12px; border-radius: 50%;
    background: #FFFFFF;
    box-shadow: 0 1px 5px rgba(0, 0, 0, 0.55);
    transform: translate(-50%, -50%) scale(0);
    transition: transform 0.14s ease;
    pointer-events: none;
  }
  .scrubber-wrap:hover .scrubber-thumb,
  .scrubber-wrap.dragging .scrubber-thumb { transform: translate(-50%, -50%) scale(1); }
  .time-tooltip {
    position: absolute; bottom: 22px; left: 0;
    transform: translateX(-50%);
    padding: 3px 8px; border-radius: 6px;
    background: rgba(20, 20, 22, 0.88);
    border: 1px solid rgba(255, 255, 255, 0.14);
    font-size: 11px; font-weight: 500;
    font-variant-numeric: tabular-nums;
    color: #F5F5F7; pointer-events: none;
    opacity: 0; transition: opacity 0.12s ease;
    white-space: nowrap;
  }
  .scrubber-wrap:hover .time-tooltip,
  .scrubber-wrap.dragging .time-tooltip { opacity: 1; }

  /* 进度条悬停画面预览（MP4 随机定位；HLS 由 hls.js 播放时不重复建流）。 */
  .frame-preview {
    position: absolute; left: 0; bottom: 31px;
    width: 190px; height: 108px;
    transform: translateX(-50%) translateY(5px);
    padding: 3px;
    border-radius: 8px;
    background: rgba(20, 20, 22, 0.94);
    border: 1px solid rgba(255, 255, 255, 0.18);
    box-shadow: 0 10px 28px rgba(0, 0, 0, 0.55);
    opacity: 0; pointer-events: none;
    transition: opacity 0.12s ease, transform 0.12s ease;
    z-index: 12;
    overflow: hidden;
  }
  .frame-preview.show { opacity: 1; transform: translateX(-50%) translateY(0); }
  .frame-preview video {
    width: 100%; height: 100%; object-fit: contain;
    display: block; background: #000; border-radius: 5px;
  }
  .frame-preview.loading::after {
    content: "正在生成预览…";
    position: absolute; inset: 0;
    display: flex; align-items: center; justify-content: center;
    background: rgba(0, 0, 0, 0.42);
    color: rgba(255, 255, 255, 0.82);
    font-size: 11px;
  }
  .frame-preview.unavailable::after {
    content: "HLS 暂不支持预览";
    position: absolute; inset: 0;
    display: flex; align-items: center; justify-content: center;
    background: rgba(0, 0, 0, 0.72);
    color: rgba(255, 255, 255, 0.82);
    font-size: 11px;
  }
  .frame-preview-time {
    position: absolute; right: 6px; bottom: 5px;
    padding: 1px 4px; border-radius: 4px;
    background: rgba(0, 0, 0, 0.72);
    color: #fff; font-size: 10px; font-variant-numeric: tabular-nums;
  }

  /* Control Row */
  .controls-row {
    display: flex; align-items: center; justify-content: space-between;
    gap: 8px; height: 30px;
  }
  .group { display: flex; align-items: center; gap: 4px; }

  .icon-btn {
    position: relative;
    height: 30px; min-width: 30px; padding: 0 6px;
    border: none; border-radius: 8px;
    background: transparent; color: var(--text-primary);
    display: inline-flex; align-items: center; justify-content: center;
    cursor: pointer; outline: none;
    transition: background 0.14s ease, color 0.14s ease, transform 0.1s ease;
  }
  .icon-btn:hover { background: rgba(255, 255, 255, 0.13); }
  .icon-btn:active { background: rgba(255, 255, 255, 0.2); transform: scale(0.95); }
  .icon-btn svg { width: 16px; height: 16px; display: block; }

  .pill-btn {
    height: 28px; padding: 0 8px; border-radius: 7px;
    border: none;
    background: transparent;
    color: var(--text-primary);
    font-size: 12px; font-weight: 500;
    font-variant-numeric: tabular-nums;
    cursor: pointer; outline: none;
    transition: background 0.14s ease, color 0.14s ease;
  }
  .pill-btn:hover { background: rgba(255, 255, 255, 0.13); }
  .pill-btn.active { background: var(--accent-soft); color: #64B2FF; }

  .time-readout {
    margin-left: 6px; font-size: 12px; font-weight: 500;
    font-variant-numeric: tabular-nums;
    color: var(--text-primary); white-space: nowrap;
  }
  .time-readout .sep, .time-readout .dur { color: var(--text-secondary); font-weight: 400; }

  /* Volume Slider */
  .vol-group { display: flex; align-items: center; gap: 4px; margin-right: 4px; }
  .vol-slider {
    -webkit-appearance: none; appearance: none;
    width: 68px; height: 4px; border-radius: 999px;
    background: rgba(255, 255, 255, 0.22);
    outline: none; cursor: pointer;
    transition: background 0.14s ease;
  }
  .vol-slider::-webkit-slider-thumb {
    -webkit-appearance: none; appearance: none;
    width: 11px; height: 11px; border-radius: 50%;
    background: #FFFFFF;
    box-shadow: 0 1px 4px rgba(0, 0, 0, 0.5);
    cursor: pointer;
    transition: transform 0.12s ease;
  }
  .vol-slider::-webkit-slider-thumb:hover { transform: scale(1.18); }

  /* Speed Popover Menu */
  .speed-wrap { position: relative; }
  .speed-menu {
    position: absolute; right: 0; bottom: 38px;
    min-width: 78px; padding: 4px; border-radius: 10px;
    background: rgba(28, 28, 30, 0.92);
    backdrop-filter: blur(24px) saturate(180%);
    border: 1px solid rgba(255, 255, 255, 0.15);
    box-shadow: 0 10px 28px rgba(0, 0, 0, 0.5);
    display: none; flex-direction: column; gap: 2px;
  }
  .speed-menu.open { display: flex; }
  .speed-item {
    border: none; background: transparent; color: var(--text-primary);
    font-size: 12px; font-variant-numeric: tabular-nums;
    padding: 5px 10px; border-radius: 6px; text-align: center;
    cursor: pointer;
  }
  .speed-item:hover { background: rgba(255, 255, 255, 0.12); }
  .speed-item.selected { background: var(--accent); color: #fff; font-weight: 600; }
</style>
</head><body>
<div id="stage" class="stage">
  <video id="video" autoplay playsinline></video>
  <div class="vignette"></div>
  <div id="spinner" class="spinner show"></div>
  <button id="centerPlay" class="center-play" aria-label="播放">
    <svg viewBox="0 0 24 24"><path d="M8 5.14v13.72a1 1 0 0 0 1.52.85l11.02-6.86a1 1 0 0 0 0-1.7L9.52 4.29A1 1 0 0 0 8 5.14z"/></svg>
  </button>
  <div id="hud" class="hud"></div>
  <div id="errorBanner" class="error-banner" role="alert"></div>

  <div id="dock" class="dock">
    <div id="scrubber" class="scrubber-wrap">
      <div class="scrubber-track">
        <div id="bufBar" class="scrubber-buffer"></div>
        <div id="playBar" class="scrubber-fill"></div>
        <div id="thumb" class="scrubber-thumb"></div>
      </div>
      <div id="timeTip" class="time-tooltip">0:00</div>
      <div id="framePreview" class="frame-preview">
        <video id="framePreviewVideo" muted playsinline preload="metadata"></video>
        <div id="framePreviewTime" class="frame-preview-time">0:00</div>
      </div>
    </div>

    <div class="controls-row">
      <div class="group">
        <button id="playBtn" class="icon-btn" title="播放 / 暂停 (Space)">
          <svg id="playIcon" viewBox="0 0 24 24" fill="currentColor"><path d="M7.5 5.2v13.6c0 .8.87 1.28 1.54.85l10.6-6.8a1 1 0 0 0 0-1.7L9.04 4.35a1 1 0 0 0-1.54.85z"/></svg>
          <svg id="pauseIcon" viewBox="0 0 24 24" fill="currentColor" style="display:none"><rect x="6" y="5" width="4.2" height="14" rx="1.4"/><rect x="13.8" y="5" width="4.2" height="14" rx="1.4"/></svg>
        </button>

        <button id="backBtn" class="icon-btn" title="快退 10 秒">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">
            <path d="M9 14l-4-3 4-3"/><path d="M5 11h9a5 5 0 1 1 0 10h-2"/>
          </svg>
        </button>

        <button id="fwdBtn" class="icon-btn" title="快进 10 秒">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">
            <path d="M15 14l4-3-4-3"/><path d="M19 11h-9a5 5 0 1 0 0 10h2"/>
          </svg>
        </button>

        <div class="time-readout">
          <span id="curTime">0:00</span><span class="sep"> / </span><span id="durTime" class="dur">0:00</span>
        </div>
      </div>

      <div class="group">
        <div class="vol-group">
          <button id="muteBtn" class="icon-btn" title="静音 (M)">
            <svg id="volHighIcon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">
              <path d="M11 5L6 9H3v6h3l5 4V5z"/><path d="M15.5 8.5a5 5 0 0 1 0 7"/><path d="M18.5 5.8a9 9 0 0 1 0 12.4"/>
            </svg>
            <svg id="volMuteIcon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" style="display:none">
              <path d="M11 5L6 9H3v6h3l5 4V5z"/><path d="M22 9l-6 6"/><path d="M16 9l6 6"/>
            </svg>
          </button>
          <input id="volSlider" class="vol-slider" type="range" min="0" max="1" step="0.01" value="1" aria-label="音量"/>
        </div>

        <div class="speed-wrap">
          <button id="speedBtn" class="pill-btn" title="倍速播放">1.0x</button>
          <div id="speedMenu" class="speed-menu">
            <button class="speed-item" data-rate="2">2.0x</button>
            <button class="speed-item" data-rate="1.5">1.5x</button>
            <button class="speed-item" data-rate="1.25">1.25x</button>
            <button class="speed-item selected" data-rate="1">1.0x</button>
            <button class="speed-item" data-rate="0.75">0.75x</button>
            <button class="speed-item" data-rate="0.5">0.5x</button>
          </div>
        </div>

        <button id="pipBtn" class="icon-btn" title="画中画" style="display:none">
          <svg viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">
            <rect x="3" y="5" width="18" height="14" rx="2.5"/><rect x="12" y="11" width="6.5" height="5" rx="1" fill="currentColor" stroke="none"/>
          </svg>
        </button>

        <button id="fsBtn" class="icon-btn" title="全屏 (F)">
          <svg id="fsEnterIcon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round">
            <path d="M4 9V5a1 1 0 0 1 1-1h4"/><path d="M20 9V5a1 1 0 0 0-1-1h-4"/>
            <path d="M4 15v4a1 1 0 0 0 1 1h4"/><path d="M20 15v4a1 1 0 0 1-1 1h-4"/>
          </svg>
          <svg id="fsExitIcon" viewBox="0 0 24 24" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" style="display:none">
            <path d="M9 4v4a1 1 0 0 1-1 1H4"/><path d="M15 4v4a1 1 0 0 0 1 1h4"/>
            <path d="M9 20v-4a1 1 0 0 0-1-1H4"/><path d="M15 20v-4a1 1 0 0 1 1-1h4"/>
          </svg>
        </button>
      </div>
    </div>
  </div>
</div>
<script>
""");
        html.Append("const restoredPosition = ").Append(restoredPosLiteral).AppendLine(";");
        html.Append("const restoredVolume = ").Append(restoredVolLiteral).AppendLine(";");
        html.Append("const allowFullscreen = ").Append(allowFullscreen ? "true" : "false").AppendLine(";");
        html.Append("const mediaIsHls = ").Append(isHls ? "true" : "false").AppendLine(";");
        html.Append("const mediaTitle = ").Append(encodedTitle).AppendLine(";");
        html.AppendLine("""
const stage = document.getElementById('stage');
const video = document.getElementById('video');
const dock = document.getElementById('dock');
const spinner = document.getElementById('spinner');
const centerPlay = document.getElementById('centerPlay');
const hud = document.getElementById('hud');
const scrubber = document.getElementById('scrubber');
const bufBar = document.getElementById('bufBar');
const playBar = document.getElementById('playBar');
const thumb = document.getElementById('thumb');
const timeTip = document.getElementById('timeTip');
const framePreview = document.getElementById('framePreview');
const framePreviewVideo = document.getElementById('framePreviewVideo');
const framePreviewTime = document.getElementById('framePreviewTime');
const playBtn = document.getElementById('playBtn');
const playIcon = document.getElementById('playIcon');
const pauseIcon = document.getElementById('pauseIcon');
const backBtn = document.getElementById('backBtn');
const fwdBtn = document.getElementById('fwdBtn');
const curTimeEl = document.getElementById('curTime');
const durTimeEl = document.getElementById('durTime');
const muteBtn = document.getElementById('muteBtn');
const volHighIcon = document.getElementById('volHighIcon');
const volMuteIcon = document.getElementById('volMuteIcon');
const volSlider = document.getElementById('volSlider');
const speedBtn = document.getElementById('speedBtn');
const speedMenu = document.getElementById('speedMenu');
const pipBtn = document.getElementById('pipBtn');
const fsBtn = document.getElementById('fsBtn');
const fsEnterIcon = document.getElementById('fsEnterIcon');
const fsExitIcon = document.getElementById('fsExitIcon');
const errorBanner = document.getElementById('errorBanner');

const showError = (message) => {
  try { console.warn('[player] ' + message); } catch {}
  if (errorBanner && message) {
    errorBanner.textContent = String(message);
    errorBanner.classList.add('show');
  }
};
const clearError = () => {
  if (errorBanner) {
    errorBanner.classList.remove('show');
    errorBanner.textContent = '';
  }
};

window.__hanimeSeekApplied = !(restoredPosition > 3);
let lastStatePostAt = 0;
function postPlaybackState(force) {
  const now = Date.now();
  if (!force && now - lastStatePostAt < 1500) return;
  lastStatePostAt = now;
  try {
    if (window.chrome && window.chrome.webview && window.chrome.webview.postMessage) {
      window.chrome.webview.postMessage({
        type: 'state',
        readyState: video.readyState || 0,
        seekApplied: window.__hanimeSeekApplied === true,
        position: Number.isFinite(video.currentTime) ? video.currentTime : 0,
        duration: Number.isFinite(video.duration) ? video.duration : 0,
        volume: Number.isFinite(video.volume) ? video.volume : 1
      });
    }
  } catch {}
}

let idleTimer = null;
let hudTimer = null;
let framePreviewTimer = null;
let framePreviewRequest = 0;
let isDragging = false;
let lastNonZeroVol = 1;
let previewSource = '';

function formatTime(sec) {
  if (!Number.isFinite(sec) || sec < 0) return '0:00';
  const total = Math.floor(sec);
  const h = Math.floor(total / 3600);
  const m = Math.floor((total % 3600) / 60);
  const s = total % 60;
  const ss = s < 10 ? '0' + s : '' + s;
  if (h > 0) return h + ':' + (m < 10 ? '0' + m : m) + ':' + ss;
  return m + ':' + ss;
}

function showHud(text) {
  hud.textContent = text;
  hud.classList.add('show');
  clearTimeout(hudTimer);
  hudTimer = setTimeout(() => hud.classList.remove('show'), 1400);
}

function wakeControls() {
  stage.classList.remove('idle');
  clearTimeout(idleTimer);
  if (!video.paused && !isDragging && !speedMenu.classList.contains('open')) {
    idleTimer = setTimeout(() => stage.classList.add('idle'), 2600);
  }
}

function isBufferedAt(target) {
  for (let i = 0; i < video.buffered.length; i++) {
    if (target >= video.buffered.start(i) - 0.1 && target <= video.buffered.end(i) + 0.1) return true;
  }
  return false;
}

function hideFramePreview() {
  framePreviewRequest++;
  clearTimeout(framePreviewTimer);
  framePreview.classList.remove('show', 'loading', 'unavailable');
}

function setFramePreviewPosition(clientX) {
  const rect = scrubber.getBoundingClientRect();
  const x = Math.max(0, Math.min(rect.width, clientX - rect.left));
  const halfWidth = Math.min(95, Math.max(0, rect.width / 2));
  const center = Math.max(halfWidth, Math.min(rect.width - halfWidth, x));
  framePreview.style.left = center + 'px';
  framePreviewTime.textContent = formatTime((video.duration || 0) * (rect.width > 0 ? x / rect.width : 0));
}

function scheduleFramePreview(clientX) {
  wakeControls();
  setFramePreviewPosition(clientX);
  clearTimeout(framePreviewTimer);
  framePreviewTimer = setTimeout(() => showFramePreview(clientX), 70);
}

function showFramePreview(clientX) {
  const duration = video.duration;
  if (!Number.isFinite(duration) || duration <= 0) return;
  const rect = scrubber.getBoundingClientRect();
  const ratio = Math.max(0, Math.min(1, (clientX - rect.left) / Math.max(1, rect.width)));
  const target = ratio * duration;
  const request = ++framePreviewRequest;
  setFramePreviewPosition(clientX);
  framePreview.classList.add('show');
  framePreview.classList.remove('unavailable');

  // HLS played by hls.js has no independent random-access preview stream. Avoid
  // creating a second HLS pipeline or disturbing the playing video.
  if (mediaIsHls && window.__hanimeHls) {
    framePreview.classList.add('unavailable');
    framePreview.classList.remove('loading');
    return;
  }

  const source = video.currentSrc || video.src;
  if (!source) return;
  if (previewSource !== source) {
    previewSource = source;
    framePreviewVideo.src = source;
    framePreviewVideo.load();
  }

  framePreview.classList.add('loading');
  const finish = () => {
    if (request !== framePreviewRequest) return;
    framePreview.classList.remove('loading');
  };
  framePreviewVideo.onloadedmetadata = () => {
    if (request !== framePreviewRequest) return;
    try { framePreviewVideo.currentTime = Math.max(0, Math.min(target, framePreviewVideo.duration || target)); }
    catch { finish(); }
  };
  framePreviewVideo.onseeked = finish;
  try {
    if (framePreviewVideo.readyState >= 1) {
      framePreviewVideo.currentTime = Math.max(0, Math.min(target, framePreviewVideo.duration || target));
    }
  } catch { finish(); }
}

function syncPlayState() {
  const paused = video.paused || video.ended;
  playIcon.style.display = paused ? 'block' : 'none';
  pauseIcon.style.display = paused ? 'none' : 'block';
  centerPlay.classList.toggle('show', paused && video.readyState >= 1);
  if (paused) {
    stage.classList.remove('idle');
    clearTimeout(idleTimer);
  } else {
    wakeControls();
  }
}

function syncProgress() {
  if (isDragging) return;
  const dur = video.duration;
  const cur = video.currentTime || 0;
  curTimeEl.textContent = formatTime(cur);
  if (Number.isFinite(dur) && dur > 0) {
    durTimeEl.textContent = formatTime(dur);
    const pct = Math.max(0, Math.min(100, (cur / dur) * 100));
    playBar.style.width = pct + '%';
    thumb.style.left = pct + '%';
    if (video.buffered && video.buffered.length > 0) {
      let end = 0;
      for (let i = 0; i < video.buffered.length; i++) {
        if (video.buffered.start(i) <= cur + 0.5 && video.buffered.end(i) > end) {
          end = video.buffered.end(i);
        }
      }
      bufBar.style.width = Math.max(0, Math.min(100, (end / dur) * 100)) + '%';
    }
  }
}

function syncVolume() {
  const muted = video.muted || video.volume === 0;
  const effective = muted ? 0 : video.volume;
  volSlider.value = String(effective);
  const pct = Math.round(effective * 100);
  volSlider.style.background = `linear-gradient(90deg, #0A84FF 0%, #0A84FF ${pct}%, rgba(255,255,255,0.22) ${pct}%, rgba(255,255,255,0.22) 100%)`;
  volHighIcon.style.display = muted ? 'none' : 'block';
  volMuteIcon.style.display = muted ? 'block' : 'none';
}

function togglePlay() {
  if (video.paused || video.ended) {
    video.play().catch(() => showHud('请点击播放按钮开始播放'));
  } else {
    video.pause();
  }
}

function seekBy(delta) {
  if (!Number.isFinite(video.duration) || video.duration <= 0) return;
  const target = Math.max(0, Math.min(video.duration, (video.currentTime || 0) + delta));
  video.currentTime = target;
  syncProgress();
  showHud((delta > 0 ? '+' : '') + delta + 's · ' + formatTime(target));
  wakeControls();
}

function setRate(rate) {
  const clamped = Math.max(0.5, Math.min(2, Math.round(rate * 4) / 4));
  video.playbackRate = clamped;
  speedBtn.textContent = (Number.isInteger(clamped) ? clamped.toFixed(1) : clamped) + 'x';
  speedBtn.classList.toggle('active', clamped !== 1);
  speedMenu.querySelectorAll('.speed-item').forEach(btn => {
    btn.classList.toggle('selected', Number(btn.dataset.rate) === clamped);
  });
  showHud('倍速 ' + speedBtn.textContent);
}

function toggleFullscreen() {
  if (!allowFullscreen) return;
  if (!document.fullscreenElement) {
    stage.requestFullscreen?.().catch(() => {});
  } else {
    document.exitFullscreen?.().catch(() => {});
  }
}

if (!allowFullscreen) {
  fsBtn.style.display = 'none';
}

if (document.pictureInPictureEnabled) {
  pipBtn.style.display = 'inline-flex';
  pipBtn.addEventListener('click', (e) => {
    e.stopPropagation();
    if (document.pictureInPictureElement) document.exitPictureInPicture?.().catch(() => {});
    else video.requestPictureInPicture?.().catch(() => {});
  });
}

if (restoredVolume !== null && restoredVolume >= 0) {
  video.volume = restoredVolume;
  if (restoredVolume > 0) lastNonZeroVol = restoredVolume;
}
syncVolume();

if (restoredPosition > 3) {
  video.addEventListener('loadedmetadata', () => {
    if (restoredPosition > 0 && video.duration > 0 && restoredPosition < video.duration - 3) {
      try {
        video.currentTime = restoredPosition;
        showHud('已从 ' + formatTime(restoredPosition) + ' 续播');
      } catch {}
    }
    window.__hanimeSeekApplied = true;
    postPlaybackState(true);
  }, { once: true });
}

video.addEventListener('loadstart', () => spinner.classList.add('show'));
video.addEventListener('waiting', () => spinner.classList.add('show'));
video.addEventListener('canplay', () => { clearError(); spinner.classList.remove('show'); syncPlayState(); syncProgress(); });
video.addEventListener('playing', () => { clearError(); spinner.classList.remove('show'); syncPlayState(); postPlaybackState(true); });
video.addEventListener('pause', () => { syncPlayState(); postPlaybackState(true); });
video.addEventListener('ended', () => { syncPlayState(); postPlaybackState(true); });
video.addEventListener('loadedmetadata', () => { syncProgress(); syncPlayState(); postPlaybackState(true); });
video.addEventListener('timeupdate', () => { syncProgress(); postPlaybackState(false); });
video.addEventListener('progress', syncProgress);
video.addEventListener('volumechange', () => { syncVolume(); postPlaybackState(true); });

playBtn.addEventListener('click', (e) => { e.stopPropagation(); togglePlay(); });
centerPlay.addEventListener('click', (e) => { e.stopPropagation(); togglePlay(); });
backBtn.addEventListener('click', (e) => { e.stopPropagation(); seekBy(-10); });
fwdBtn.addEventListener('click', (e) => { e.stopPropagation(); seekBy(10); });

muteBtn.addEventListener('click', (e) => {
  e.stopPropagation();
  if (video.muted || video.volume === 0) {
    video.muted = false;
    video.volume = lastNonZeroVol > 0 ? lastNonZeroVol : 0.8;
    showHud('音量 ' + Math.round(video.volume * 100) + '%');
  } else {
    lastNonZeroVol = video.volume;
    video.muted = true;
    showHud('已静音');
  }
});

volSlider.addEventListener('input', (e) => {
  e.stopPropagation();
  const val = parseFloat(volSlider.value);
  video.muted = val === 0;
  video.volume = val;
  if (val > 0) lastNonZeroVol = val;
  showHud(val === 0 ? '已静音' : '音量 ' + Math.round(val * 100) + '%');
});

speedBtn.addEventListener('click', (e) => {
  e.stopPropagation();
  speedMenu.classList.toggle('open');
  wakeControls();
});
speedMenu.addEventListener('click', (e) => {
  e.stopPropagation();
  const btn = e.target.closest('.speed-item');
  if (!btn) return;
  setRate(parseFloat(btn.dataset.rate));
  speedMenu.classList.remove('open');
});
document.addEventListener('click', () => speedMenu.classList.remove('open'));

fsBtn.addEventListener('click', (e) => { e.stopPropagation(); toggleFullscreen(); });
document.addEventListener('fullscreenchange', () => {
  const isFs = !!document.fullscreenElement;
  fsEnterIcon.style.display = isFs ? 'none' : 'block';
  fsExitIcon.style.display = isFs ? 'block' : 'none';
  wakeControls();
});

// Scrubber pointer interactions
function ratioFromClientX(clientX) {
  const rect = scrubber.getBoundingClientRect();
  return Math.max(0, Math.min(1, (clientX - rect.left) / Math.max(1, rect.width)));
}

function updateScrubPreview(clientX, commitSeek) {
  const ratio = ratioFromClientX(clientX);
  const pct = ratio * 100;
  timeTip.style.left = pct + '%';
  const dur = video.duration;
  if (Number.isFinite(dur) && dur > 0) {
    const target = ratio * dur;
    timeTip.textContent = formatTime(target);
    if (isDragging || commitSeek) {
      playBar.style.width = pct + '%';
      thumb.style.left = pct + '%';
      curTimeEl.textContent = formatTime(target);
      if (commitSeek) video.currentTime = target;
    }
  }
}

scrubber.addEventListener('pointerdown', (e) => {
  e.stopPropagation();
  isDragging = true;
  scrubber.classList.add('dragging');
  scrubber.setPointerCapture?.(e.pointerId);
  updateScrubPreview(e.clientX, true);
  wakeControls();
});
scrubber.addEventListener('pointermove', (e) => {
  updateScrubPreview(e.clientX, isDragging);
  scheduleFramePreview(e.clientX);
});
scrubber.addEventListener('pointerup', (e) => {
  if (!isDragging) return;
  updateScrubPreview(e.clientX, true);
  isDragging = false;
  scrubber.classList.remove('dragging');
  scrubber.releasePointerCapture?.(e.pointerId);
  wakeControls();
});
scrubber.addEventListener('pointercancel', () => {
  isDragging = false;
  scrubber.classList.remove('dragging');
  hideFramePreview();
});
scrubber.addEventListener('pointerleave', hideFramePreview);

// Stage click / double-click & auto-hide
let clickTimer = null;
stage.addEventListener('click', (e) => {
  if (e.target.closest('#dock') || e.target.closest('#centerPlay')) return;
  clearTimeout(clickTimer);
  clickTimer = setTimeout(() => togglePlay(), 170);
});
stage.addEventListener('dblclick', (e) => {
  if (e.target.closest('#dock') || e.target.closest('#centerPlay')) return;
  clearTimeout(clickTimer);
  toggleFullscreen();
});
stage.addEventListener('mousemove', wakeControls);
stage.addEventListener('mouseleave', () => {
  if (!video.paused && !isDragging) stage.classList.add('idle');
});
dock.addEventListener('mouseenter', wakeControls);
dock.addEventListener('mouseleave', wakeControls);

// Keyboard shortcuts
document.addEventListener('keydown', (e) => {
  if (e.metaKey || e.ctrlKey || e.altKey) return;
  switch (e.code) {
    case 'Space':
    case 'KeyK':
      e.preventDefault();
      togglePlay();
      break;
    case 'ArrowLeft':
      e.preventDefault();
      seekBy(e.shiftKey ? -15 : -5);
      break;
    case 'ArrowRight':
      e.preventDefault();
      seekBy(e.shiftKey ? 15 : 5);
      break;
    case 'ArrowUp':
      e.preventDefault();
      video.muted = false;
      video.volume = Math.min(1, Math.round((video.volume + 0.05) * 100) / 100);
      lastNonZeroVol = video.volume;
      showHud('音量 ' + Math.round(video.volume * 100) + '%');
      wakeControls();
      break;
    case 'ArrowDown':
      e.preventDefault();
      video.volume = Math.max(0, Math.round((video.volume - 0.05) * 100) / 100);
      video.muted = video.volume === 0;
      if (video.volume > 0) lastNonZeroVol = video.volume;
      showHud(video.volume === 0 ? '已静音' : '音量 ' + Math.round(video.volume * 100) + '%');
      wakeControls();
      break;
    case 'KeyM':
      e.preventDefault();
      muteBtn.click();
      break;
    case 'KeyF':
      e.preventDefault();
      toggleFullscreen();
      break;
    case 'BracketRight':
      e.preventDefault();
      setRate(video.playbackRate + 0.25);
      break;
    case 'BracketLeft':
      e.preventDefault();
      setRate(video.playbackRate - 0.25);
      break;
    case 'Backslash':
      e.preventDefault();
      setRate(1);
      break;
  }
});

try {
""");
        html.AppendLine(hlsPlayer);
        html.AppendLine("""
} catch (exception) {
  showError(exception && exception.message ? exception.message : '播放器初始化失败');
  spinner.classList.remove('show');
}
window.addEventListener('beforeunload', () => { try { if (window.__hanimeHls) window.__hanimeHls.destroy(); } catch {} });
</script></body></html>
""");
        return html.ToString();
    }

    private static string BuildPlayerScript(bool isHls, string encodedUrl, string mimeType)
    {
        if (!isHls)
        {
            return
                "video.src = " + encodedUrl + "; video.type = " + JsonSerializer.Serialize(mimeType) + ";" +
                "video.addEventListener('error', () => { spinner.classList.remove('show'); showError('视频加载失败: ' + (video.error ? (video.error.code + ' ' + (video.error.message || '')) : '未知错误')); });" +
                "video.play().catch(() => { spinner.classList.remove('show'); centerPlay.classList.add('show'); showHud('点击屏幕开始播放'); });";
        }

        var script = new StringBuilder(1400);
        script.Append("const hlsUrl = ").Append(encodedUrl).AppendLine(";");
        // hls.min.js 已由 PlayerWindow 通过 AddScriptToExecuteOnDocumentCreatedAsync 注入，这里直接用 window.Hls。
        script.AppendLine("if (video.canPlayType('application/vnd.apple.mpegurl') || video.canPlayType('application/x-mpegURL')) {");
        script.AppendLine("    video.src = hlsUrl;");
        script.AppendLine("    video.addEventListener('error', () => { spinner.classList.remove('show'); showError('视频加载失败: ' + (video.error ? video.error.code : '未知错误')); });");
        script.AppendLine("    video.play().catch(() => { spinner.classList.remove('show'); centerPlay.classList.add('show'); showHud('点击屏幕开始播放'); });");
        script.AppendLine("} else if (window.Hls && window.Hls.isSupported()) {");
        script.AppendLine("    const hls = new window.Hls({ enableWorker: true, lowLatencyMode: false, backBufferLength: 30 });");
        script.AppendLine("    window.__hanimeHls = hls;");
        script.AppendLine("    let hlsNetworkRetries = 0;");
        script.AppendLine("    let hlsMediaRetries = 0;");
        script.AppendLine("    hls.on(window.Hls.Events.ERROR, (_, data) => {");
        script.AppendLine("        if (!data || !data.fatal) return;");
        script.AppendLine("        if (data.type === window.Hls.ErrorTypes.NETWORK_ERROR && hlsNetworkRetries < 3) {");
        script.AppendLine("            hlsNetworkRetries++;");
        script.AppendLine("            showHud('网络波动，正在恢复播放 (' + hlsNetworkRetries + '/3)');");
        script.AppendLine("            hls.startLoad();");
        script.AppendLine("            return;");
        script.AppendLine("        }");
        script.AppendLine("        if (data.type === window.Hls.ErrorTypes.MEDIA_ERROR && hlsMediaRetries < 2) {");
        script.AppendLine("            hlsMediaRetries++;");
        script.AppendLine("            showHud('媒体解码异常，正在自动恢复...');");
        script.AppendLine("            hls.recoverMediaError();");
        script.AppendLine("            return;");
        script.AppendLine("        }");
        script.AppendLine("        spinner.classList.remove('show');");
        script.AppendLine("        showError('HLS 播放失败: ' + (data.details || data.type || '未知错误'));");
        script.AppendLine("        try { hls.destroy(); } catch {}");
        script.AppendLine("        if (window.__hanimeHls === hls) window.__hanimeHls = null;");
        script.AppendLine("    });");
        script.AppendLine("    hls.loadSource(hlsUrl);");
        script.AppendLine("    hls.attachMedia(video);");
        script.AppendLine("} else {");
        script.AppendLine("    spinner.classList.remove('show');");
        script.AppendLine("    showError('播放器脚本加载失败或当前环境不支持 HLS 播放。');");
        script.AppendLine("}");
        return script.ToString();
    }
}

// VibeSkua game view: loads Ruffle and the game through skua.swf, tunnels the game's sockets to the app, measures.
// Ported from the game view spike (Skua.Droid.RuffleSpike/web/spike.js).
//
// Reporting: every record is one console line "[vgame] {json}", read by the app in WebChromeClient.onConsoleMessage.
// Nothing here logs packet contents, typed text, the login handed over for auto-login, or anything the game sends.
(() => {
  "use strict";

  const PREFIX = "[vgame] ";
  const marks = Object.create(null);
  const now = () => Math.round(performance.now());
  const statusEl = document.getElementById("status");

  function emit(type, data) {
    try {
      console.info(PREFIX + JSON.stringify(Object.assign({ t: now(), type }, data || {})));
    } catch (e) { /* never let reporting break the page */ }
  }
  function mark(name, extra) {
    if (marks[name] !== undefined) return;
    marks[name] = now();
    emit("mark", Object.assign({ name }, extra || {}));
    if (statusEl) statusEl.textContent = name === "login_screen" || name === "in_game" ? "" : name.replace(/_/g, " ");
  }
  function stage(name) { emit("stage", { name }); }
  function clip(s, n) { s = String(s); return s.length > n ? s.slice(0, n) + "..." : s; }

  // ---- Private channel to the app: game sockets (Ruffle's socketProxy URLs under BRIDGE_PREFIX) and the login ----
  // The app hands the port over with WebView.postWebMessage (only to this origin, https://game.aq.com) right after
  // the page loads. Messages from the app: "O|id", "D|id|b64", "C|id|reason" (sockets), "L|b64user|b64pass" (auto-login).
  const RealWebSocket = window.WebSocket;
  const BRIDGE_PREFIX = "wss://vibeskua-bridge.invalid/";
  const bridgeSockets = new Map();
  const pendingToApp = [];
  let bridgePort = null, nextSocketId = 1;

  function toApp(msg) { if (bridgePort) bridgePort.postMessage(msg); else pendingToApp.push(msg); }
  function toBase64(u8) {
    let s = "";
    for (let i = 0; i < u8.length; i += 0x8000) s += String.fromCharCode.apply(null, u8.subarray(i, i + 0x8000));
    return btoa(s);
  }
  function fromBase64(b64) {
    const bin = atob(b64), u8 = new Uint8Array(bin.length);
    for (let i = 0; i < bin.length; i++) u8[i] = bin.charCodeAt(i);
    return u8;
  }
  window.addEventListener("message", (e) => {
    if (bridgePort || e.data !== "vibeskua-bridge" || !e.ports || e.ports.length !== 1) return;
    bridgePort = e.ports[0];
    bridgePort.onmessage = (m) => {
      const msg = String(m.data);
      if (msg.startsWith("L|")) { receiveLogin(msg); return; }
      const a = msg.indexOf("|"), b = msg.indexOf("|", a + 1);
      const kind = msg.slice(0, a), id = b < 0 ? msg.slice(a + 1) : msg.slice(a + 1, b), rest = b < 0 ? "" : msg.slice(b + 1);
      const s = bridgeSockets.get(id);
      if (!s) return;
      if (kind === "O") s._opened(); else if (kind === "D") s._data(rest); else if (kind === "C") s._closed(rest);
    };
    for (const msg of pendingToApp.splice(0)) bridgePort.postMessage(msg);
    emit("bridge_channel_ready");
  });

  class BridgeSocket extends EventTarget {
    constructor(url) {
      super();
      const parts = url.slice(BRIDGE_PREFIX.length).split("/");
      this.url = url; this.protocol = ""; this.extensions = ""; this.bufferedAmount = 0; this.binaryType = "blob";
      this.readyState = 0; this.onopen = null; this.onmessage = null; this.onerror = null; this.onclose = null;
      this._id = String(nextSocketId++);
      bridgeSockets.set(this._id, this);
      emit("socket_open", { host: clip(parts[0], 80), port: +parts[1] });
      toApp("o|" + this._id + "|" + parts[0] + "|" + parts[1]);
    }
    _fire(ev) {
      const h = this["on" + ev.type];
      try { if (typeof h === "function") h.call(this, ev); } finally { this.dispatchEvent(ev); }
    }
    _opened() {
      if (this.readyState !== 0) return;
      this.readyState = 1;
      emit("socket_connected");
      this._fire(new Event("open"));
    }
    _data(b64) {
      if (this.readyState !== 1) return;
      const u8 = fromBase64(b64);
      this._fire(new MessageEvent("message", { data: this.binaryType === "arraybuffer" ? u8.buffer : new Blob([u8]) }));
    }
    _closed(reason) {
      if (this.readyState === 3) return;
      const wasOpen = this.readyState === 1;
      this.readyState = 3;
      bridgeSockets.delete(this._id);
      emit("socket_closed", { reason: clip(reason, 60) });
      if (!wasOpen) this._fire(new Event("error"));
      this._fire(new CloseEvent("close", { code: wasOpen ? 1000 : 1006, reason: "", wasClean: wasOpen }));
    }
    send(data) {
      if (this.readyState === 0) throw new DOMException("Still in CONNECTING state.", "InvalidStateError");
      if (this.readyState !== 1) return;
      // Ruffle (gloo-net) sends every chunk as a Blob, which can only be read asynchronously: chain the sends so
      // they reach the app in order.
      let bytes;
      if (typeof data === "string") bytes = Promise.resolve(new TextEncoder().encode(data));
      else if (data instanceof Blob) bytes = data.arrayBuffer().then((b) => new Uint8Array(b));
      else if (data instanceof ArrayBuffer) bytes = Promise.resolve(new Uint8Array(data.slice(0)));
      else if (ArrayBuffer.isView(data)) bytes = Promise.resolve(new Uint8Array(data.buffer.slice(data.byteOffset, data.byteOffset + data.byteLength)));
      else throw new TypeError("unsupported data");
      this._sendChain = (this._sendChain || Promise.resolve())
        .then(() => bytes)
        .then((u8) => { if (this.readyState === 1) toApp("d|" + this._id + "|" + toBase64(u8)); })
        .catch((e) => emit("js_error", { msg: "bridge send: " + clip(e && e.message || e, 100) }));
    }
    close() {
      if (this.readyState >= 2) return;
      toApp("c|" + this._id);
      this._closed("page closed");
    }
  }
  function PatchedWebSocket(url, protocols) {
    if (typeof url === "string" && url.startsWith(BRIDGE_PREFIX)) return new BridgeSocket(url);
    // Only the bridge is used; any other WebSocket is the game asking for something the app does not allow.
    emit("websocket_refused", { url: clip(String(url).split("?")[0], 80) });
    throw new DOMException("WebSockets other than the app's bridge are not allowed.", "SecurityError");
  }
  // Nothing reachable from the patched constructor leads back to the browser's WebSocket: its prototype is the bridge
  // sockets' own (so `instanceof WebSocket` holds for them), whose constructor is the patched function. The page's
  // Content-Security-Policy (connect-src, set by the app) is what actually refuses any other connection; this only
  // keeps the shim from handing the original out.
  PatchedWebSocket.prototype = BridgeSocket.prototype;
  Object.defineProperty(BridgeSocket.prototype, "constructor", { value: PatchedWebSocket, writable: false, enumerable: false, configurable: false });
  for (const k of ["CONNECTING", "OPEN", "CLOSING", "CLOSED"]) {
    PatchedWebSocket[k] = RealWebSocket[k];
    BridgeSocket[k] = RealWebSocket[k];
    BridgeSocket.prototype[k] = RealWebSocket[k];
  }
  window.WebSocket = PatchedWebSocket;
  // WebRTC is not covered by the CSP (Chromium has no webrtc directive) and the game never uses it.
  for (const k of ["RTCPeerConnection", "webkitRTCPeerConnection", "RTCDataChannel", "RTCSessionDescription", "RTCIceCandidate"]) {
    try { delete window[k]; } catch (e) { /* ignore */ }
  }
  // A service worker registered by anything on game.aq.com before (the HTTP and storage wipe should already have
  // removed it): unregister. The CSP's worker-src 'none' refuses new registrations.
  try {
    if (navigator.serviceWorker && navigator.serviceWorker.getRegistrations) {
      navigator.serviceWorker.getRegistrations().then((rs) => rs.forEach((r) => r.unregister())).catch(() => {});
    }
  } catch (e) { /* ignore */ }

  // ---- WebAssembly memory (Ruffle's heap: by far the largest part of its memory) ----
  let wasmMemory = null;
  function captureWasm(result) {
    try {
      const inst = result && (result.instance || result);
      const exp = inst && inst.exports;
      if (exp) {
        for (const k of Object.keys(exp)) {
          if (exp[k] instanceof WebAssembly.Memory) { wasmMemory = exp[k]; break; }
        }
      }
      mark("wasm_instantiated");
    } catch (e) { /* ignore */ }
    return result;
  }
  const origInstantiate = WebAssembly.instantiate;
  WebAssembly.instantiate = function () { return origInstantiate.apply(this, arguments).then(captureWasm); };
  if (WebAssembly.instantiateStreaming) {
    const origStreaming = WebAssembly.instantiateStreaming;
    WebAssembly.instantiateStreaming = function () { return origStreaming.apply(this, arguments).then(captureWasm); };
  }

  // ---- Rendered frames and Ruffle's ticks ----
  // The page runs no animation-frame loop of its own: one would keep the WebView producing frames at the display's
  // refresh rate even while Ruffle (lowPowerFramePacing) sleeps between its 4 frames per second.
  // A frame counts when Ruffle drew anything in a task (the first draw call of the task); a tick is one
  // animation-frame callback Ruffle asked for, timed (tick + render) for the p95/p99 in the samples.
  let renderedFrames = 0, drawPending = false;
  function onDraw() {
    if (drawPending) return;
    drawPending = true;
    Promise.resolve().then(() => { drawPending = false; renderedFrames++; });
  }
  function countCalls(proto, name) {
    if (!proto || typeof proto[name] !== "function") return;
    const orig = proto[name];
    proto[name] = function () { onDraw(); return orig.apply(this, arguments); };
  }
  countCalls(window.WebGLRenderingContext && WebGLRenderingContext.prototype, "clear");
  countCalls(window.WebGL2RenderingContext && WebGL2RenderingContext.prototype, "clear");
  countCalls(window.GPUQueue && GPUQueue.prototype, "submit");
  countCalls(window.CanvasRenderingContext2D && CanvasRenderingContext2D.prototype, "setTransform");

  const SLOW_TICK_MS = 50;
  let rafTicks = 0, slowTicks = 0, tickTimes = [];
  const realRequestAnimationFrame = window.requestAnimationFrame;
  if (typeof realRequestAnimationFrame === "function") {
    window.requestAnimationFrame = function (callback) {
      return realRequestAnimationFrame.call(window, (ts) => {
        const t0 = performance.now();
        try { return callback(ts); } finally {
          const d = performance.now() - t0;
          rafTicks++;
          if (d > SLOW_TICK_MS) slowTicks++;
          if (tickTimes.length < 2000) tickTimes.push(d);
        }
      });
    };
  }
  function percentile(sorted, p) { return sorted.length ? sorted[Math.min(sorted.length - 1, Math.floor(sorted.length * p))] : 0; }

  // ---- Main-thread long tasks (jank) ----
  let longTaskMs = 0, longTaskCount = 0, longestTask = 0;
  try {
    new PerformanceObserver((list) => {
      for (const e of list.getEntries()) {
        longTaskMs += e.duration; longTaskCount++;
        if (e.duration > longestTask) longestTask = e.duration;
      }
    }).observe({ type: "longtask", buffered: true });
  } catch (e) { /* not supported */ }

  // ---- Ruffle console output: instance info and errors (no trace output: logLevel stays at warn) ----
  const origLog = console.log;
  console.log = function () {
    try {
      const first = String(arguments[0] || "");
      if (first.indexOf("New Ruffle instance created") >= 0) mark("ruffle_instance", { info: clip(first.replace(/^%c/, ""), 200) });
    } catch (e) { /* ignore */ }
    return origLog.apply(this, arguments);
  };
  window.addEventListener("error", (e) => emit("js_error", { msg: clip(e.message || e, 300) }));
  window.addEventListener("unhandledrejection", (e) => emit("js_error", { msg: clip((e.reason && e.reason.message) || e.reason, 300) }));

  // ---- Game API requests: a request that never answers must not leave the client waiting forever ----
  // AQW's login API sometimes never answers ("Authenticating Account Info..." forever). A request under /game/api/
  // that has not answered (status and headers) within API_TIMEOUT_MS is aborted, so the client sees an error and the
  // user can try again. Downloads (the game, maps) are not affected.
  const API_TIMEOUT_MS = 30000;
  const realFetch = window.fetch;
  if (typeof realFetch === "function") {
    window.fetch = function (input, init) {
      let path = "";
      try { path = new URL(String(input && typeof input === "object" && "url" in input ? input.url : input), location.href).pathname; }
      catch (e) { /* not a URL: left alone */ }
      if (!path.startsWith("/game/api/") || typeof AbortController !== "function") return realFetch.apply(this, arguments);
      const ctl = new AbortController();
      const outer = (init && init.signal) || (input && typeof input === "object" && input.signal) || null;
      if (outer) {
        if (outer.aborted) ctl.abort(); else outer.addEventListener("abort", () => ctl.abort(), { once: true });
      }
      const timer = setTimeout(() => { emit("api_timeout", { path: clip(path, 60) }); ctl.abort(); }, API_TIMEOUT_MS);
      return realFetch.call(this, input, Object.assign({}, init || {}, { signal: ctl.signal }))
        .finally(() => clearTimeout(timer));
    };
  }

  // ---- Config ----
  let cfg = null, player = null, packets = 0;

  // Calls an ExternalInterface callback of skua.swf; undefined if it is not there (yet) or threw.
  function call(name) {
    if (!player || typeof player[name] !== "function") return undefined;
    try { return player[name].apply(player, Array.prototype.slice.call(arguments, 1)); }
    catch (e) { return undefined; }
  }

  // ---- In game: the client's own signals (checked against the decompiled client, 2026-11) ----
  // * The server's "moveToArea" response is the join of a map (Game.as handles it; World sets myAvatar from the
  //   room's user list). It arrives through skua.swf's packet hooks (pext: the SmartFox extension response;
  //   packetFromServer: the raw text), which do not depend on reading game objects from JS.
  // * Polled, as Skua.Core's Player.LoggedIn does: sfc.isConnected (isLoggedIn), world.myAvatar not null, and
  //   world.mapLoadInProgress false. The spike polled world.myAvatar.pMC, which never reported in game.
  let joinSeen = false;
  function noteServerText(text) {
    if (typeof text === "string" && text.indexOf("moveToArea") >= 0) joinSeen = true;
  }

  // ---- ExternalInterface.call (SWF -> page) ----
  // Our Ruffle build does not evaluate the name as JavaScript (upstream uses `new Function`, which needs
  // 'unsafe-eval' in the page's CSP): it calls the global ruffleExternalInterfaceCall(name, args), defined here once,
  // non-writable. Only the handlers below can be reached; any other name (a browser function such as eval or
  // window.open, an expression, skua.swf's "pre-load") is refused: the SWF gets undefined, as for a missing function.
  // skua.swf calls ExternalInterface.call(name, restArray): each handler gets one array argument.
  const externalHandlers = new Map();
  const refusedExternal = new Set();
  function installSkuaHandlers() {
    const h = (name, fn) => externalHandlers.set(name, fn);
    h("requestLoadGame", function () {
      mark("skua_swf_ready");
      setTimeout(() => { mark("load_client_called"); call("loadClient"); }, 0);
    });
    h("loaded", function () { mark("game_swf_loaded"); });
    h("debug", function (args) { emit("as3_debug", { msg: clip(args && args[0], 300) }); });
    // Packets: counted and checked for the map join only, never logged or kept.
    h("pext", function (args) { packets++; noteServerText(args && args[0]); });
    h("packetFromServer", function (args) { packets++; noteServerText(args && args[0]); });
    h("packet", function () { packets++; });
    h("connectionLost", function () { emit("connection_lost"); joinSeen = false; });
    h("openWebsite", function () { emit("open_website_ignored"); });
    h("userIntentionalAction", function (args) { emit("user_action", { action: clip(args && args[0], 40) }); });
  }
  function externalCall(name, args) {
    const fn = typeof name === "string" ? externalHandlers.get(name) : undefined;
    if (!fn) {
      const key = clip(name, 40);
      if (refusedExternal.size < 20 && !refusedExternal.has(key)) { refusedExternal.add(key); emit("external_call_refused", { name: key }); }
      throw new Error("ExternalInterface.call refused");
    }
    return fn.apply(null, Array.isArray(args) ? args : []);
  }
  Object.defineProperty(window, "ruffleExternalInterfaceCall", { value: externalCall, writable: false, configurable: false, enumerable: false });

  // ---- Auto-login: the app hands the stored login over the private port only when the user asks ----
  let pendingLogin = null, loginScreenVisible = false;
  function decodeUtf8(b64) { return new TextDecoder().decode(fromBase64(b64)); }
  function receiveLogin(msg) {
    const p = msg.split("|");
    if (p.length !== 3) return;
    try { pendingLogin = { u: decodeUtf8(p[1]), p: decodeUtf8(p[2]), until: Date.now() + 120000 }; }
    catch (e) { pendingLogin = null; return; }
    emit("autologin_received");
    tryLogin();
  }
  function tryLogin() {
    if (!pendingLogin) return;
    if (Date.now() > pendingLogin.until) { pendingLogin = null; emit("autologin_expired"); return; }
    if (!loginScreenVisible) return;
    const l = pendingLogin;
    pendingLogin = null;
    // The game's own login (Game.login(user, pass): the web login, then the server list), as Skua's ScriptServers does.
    const r = call("callGameFunction", "login", l.u, l.p);
    l.u = l.p = null;
    emit(r === undefined ? "autologin_failed" : "autologin_sent");
  }

  // ---- Frame rate: the client loads (first load, server connect, map loads) at 24 fps, which makes those steps
  // several times faster than at the configured rate; on the login screen and in game it runs at the configured rate.
  // Ruffle's frameRate option forces the rate (the game's own stage.frameRate changes are ignored); our build's
  // setFrameRate changes it at run time.
  // The first load is boosted for at most FIRST_LOAD_BOOST_MS (a game that never reaches its login screen must not keep
  // running at the loading rate). config.json may set loadingFrameRate (the measurements set it to the frame rate).
  const FIRST_LOAD_BOOST_MS = 60000;
  let currentFps = null;
  function setFrameRate(fps) {
    if (!player || fps === currentFps) return;
    try {
      const api = typeof player.ruffle === "function" ? player.ruffle() : null;
      if (api && typeof api.setFrameRate === "function") { api.setFrameRate(fps); currentFps = fps; emit("frame_rate", { fps }); }
    } catch (e) { /* stays at the configured rate */ }
  }
  function updateFrameRate(loading) {
    const target = cfg.frameRate || 4, loadingFps = cfg.loadingFrameRate || 24;
    setFrameRate(loading && loadingFps > target ? loadingFps : target);
  }

  let lastState = "", inGame = false, lastConnected = null;
  function pollGame() {
    const loginVisible = call("getGameObject", "mcLogin.visible") === "true";
    loginScreenVisible = loginVisible && call("isNull", "mcLogin.ni") === "false";
    if (loginScreenVisible) { mark("login_screen"); stage("login_screen"); }
    tryLogin();
    const connected = call("isLoggedIn");
    if (connected !== undefined && connected !== lastConnected) {
      lastConnected = connected;
      emit("socket_state", { connected: connected === "true" });
      if (connected === "true") mark("socket_connected");
    }
    if (call("isKicked") === "true") emit("kicked_or_warning", { msg: clip(call("getActiveModalMessage") || "", 200) });
    const avatar = call("isNull", "world.myAvatar");
    const mapLoading = call("getGameObject", "world.mapLoadInProgress");
    const state = [connected, avatar, mapLoading, loginVisible, joinSeen].join(",");
    if (state !== lastState) { lastState = state; emit("game_state", { connected, avatarNull: avatar, mapLoading, loginVisible, joinSeen }); }
    const polledIn = connected === "true" && avatar === "false" && mapLoading !== "true";
    // When reading game objects fails altogether (every call undefined), the join packet alone counts.
    const nowInGame = polledIn || (joinSeen && connected !== "false" && avatar === undefined);
    if (nowInGame && !inGame) {
      mark("in_game");
      stage("in_game");
      applyModules();
    }
    if (inGame && !nowInGame && connected === "false") { emit("left_game"); stage("left_game"); }
    if (!nowInGame && connected === "false") joinSeen = false;
    inGame = nowInGame;
    // Loading: before the login screen first shows, from the game server connection until in game, and map loads.
    const firstLoad = marks.login_screen === undefined && now() - marks.page_start < FIRST_LOAD_BOOST_MS;
    updateFrameRate(firstLoad || (nowInGame ? mapLoading === "true" : connected === "true"));
  }

  function applyModules() {
    const m = cfg.modules || {};
    const done = [];
    if (m.hidePlayers) { call("modEnable", "HidePlayers"); done.push("HidePlayers"); }
    if (m.disableFX) { call("modEnable", "DisableFX"); done.push("DisableFX"); }
    if (m.killLag) { call("killLag", true); done.push("killLag"); }
    emit("modules_applied", { modules: done });
  }

  // ---- Periodic samples ----
  let lastSample = performance.now(), lastFrames = 0, lastRaf = 0, lastLong = 0, lastPackets = 0, lastSlow = 0;
  function sample() {
    const t = performance.now(), dt = (t - lastSample) / 1000;
    if (dt <= 0) return;
    const sorted = tickTimes.sort((a, b) => a - b);
    const rec = {
      fps: +((renderedFrames - lastFrames) / dt).toFixed(2),
      raf: +((rafTicks - lastRaf) / dt).toFixed(1),
      longTaskPct: +(((longTaskMs - lastLong) / 10) / dt).toFixed(1),
      packetsPerSec: +((packets - lastPackets) / dt).toFixed(1),
      tickP95: +percentile(sorted, 0.95).toFixed(1),
      tickP99: +percentile(sorted, 0.99).toFixed(1),
      slowTicks: slowTicks - lastSlow,
    };
    tickTimes = [];
    lastSample = t; lastFrames = renderedFrames; lastRaf = rafTicks; lastLong = longTaskMs; lastPackets = packets; lastSlow = slowTicks;
    emit("fps", rec);
  }
  function memSample() {
    const rec = {};
    if (wasmMemory) rec.wasmMB = +(wasmMemory.buffer.byteLength / 1048576).toFixed(1);
    if (performance.memory) {
      rec.jsHeapMB = +(performance.memory.usedJSHeapSize / 1048576).toFixed(1);
      rec.jsHeapTotalMB = +(performance.memory.totalJSHeapSize / 1048576).toFixed(1);
    }
    rec.longTasks = longTaskCount; rec.longestTaskMs = Math.round(longestTask);
    emit("mem", rec);
  }
  function checkPanic() {
    const root = player && player.shadowRoot;
    const panic = root && root.getElementById("panic");
    if (panic && !marks.ruffle_panic) {
      const body = root.getElementById("panic-body");
      mark("ruffle_panic", { msg: clip(body ? body.textContent : panic.textContent, 500) });
    }
  }

  function loadScript(src) {
    return new Promise((resolve, reject) => {
      const s = document.createElement("script");
      s.src = src; s.onload = resolve; s.onerror = () => reject(new Error("failed to load " + src));
      document.head.appendChild(s);
    });
  }

  async function main() {
    mark("page_start");
    cfg = await (await fetch("config.json", { cache: "no-store" })).json();
    emit("config", {
      frameRate: cfg.frameRate, quality: cfg.quality, pixelRatio: cfg.pixelRatio, renderer: cfg.renderer,
      maxExecutionDuration: cfg.maxExecutionDuration, modules: cfg.modules, mute: cfg.mute,
      socketProxies: (cfg.socketProxy || []).length,
      ua: clip(navigator.userAgent, 200), dpr: window.devicePixelRatio,
      screen: window.innerWidth + "x" + window.innerHeight,
    });

    // Render resolution: Ruffle sizes its canvas as CSS size x devicePixelRatio, read on every tick.
    const realRatio = window.devicePixelRatio;
    const cap = parseFloat(cfg.pixelRatio);
    if (cap > 0 && cap < realRatio) {
      Object.defineProperty(window, "devicePixelRatio", { configurable: true, get: () => cap });
    }
    emit("pixel_ratio", { real: realRatio, used: window.devicePixelRatio });

    // Our own build of Ruffle 0.7.1 plus the patches in Skua.App.Droid/ruffle-patches (build-ruffle.sh).
    const ruffleDir = "ruffle-0.7.1-vs";
    installSkuaHandlers();
    window.RufflePlayer = window.RufflePlayer || {};
    window.RufflePlayer.config = {
      publicPath: ruffleDir + "/",
      polyfills: false,
      autoplay: "on",
      unmuteOverlay: "hidden",
      splashScreen: false,
      letterbox: "on",
      contextMenu: "rightClickOnly",
      favorFlash: false,
      warnOnUnsupportedContent: false,
      logLevel: cfg.logLevel || "warn",
      allowScriptAccess: true,
      allowNetworking: "all",
      openUrlMode: "deny",
      upgradeToHttps: true,
      maxExecutionDuration: cfg.maxExecutionDuration || 60,
      frameRate: cfg.frameRate || null,
      quality: cfg.quality || null,
      preferredRenderer: cfg.renderer && cfg.renderer !== "auto" ? cfg.renderer : null,
      socketProxy: cfg.socketProxy || [],
      // In the background (app switched away, screen off) the game keeps its connection: Ruffle ticks about once a
      // second from a main-thread timer (no worker: the CSP refuses workers) and draws nothing, until the view comes
      // back or closes itself after two minutes.
      backgroundExecutionMode: "throttled",
      // At 4 fps, sleep between frames instead of ticking on every display refresh (input wakes Ruffle at once).
      lowPowerFramePacing: true,
      base: "https://game.aq.com/game/",
    };

    await loadScript(ruffleDir + "/ruffle.js");
    mark("ruffle_js_loaded");

    const ruffle = window.RufflePlayer.newest();
    player = ruffle.createPlayer();
    player.id = "player";
    document.getElementById("game").appendChild(player);
    player.addEventListener("loadedmetadata", () => mark("first_frame_metadata"));
    player.addEventListener("loadeddata", () => {
      mark("first_frame");
      if (cfg.mute) { try { player.volume = 0; } catch (e) { /* ignore */ } }
    });

    emit("load_swf", { which: "skua" });
    await player.load({ url: "skua.swf", parameters: {}, allowScriptAccess: true });
    mark("swf_load_started");

    updateFrameRate(true);
    setInterval(pollGame, 1000);
    setInterval(sample, 2000);
    setInterval(memSample, 10000);
    setInterval(checkPanic, 1000);
    memSample();
  }

  // Host hooks (the app calls these through evaluateJavascript; none takes or returns anything secret).
  window.vgame = {
    suspend() { try { player && player.suspend(); emit("suspended"); } catch (e) { /* ignore */ } },
    resume() { try { player && player.resume(); emit("resumed"); } catch (e) { /* ignore */ } },
    snapshot() { sample(); memSample(); },
    // Liveness: the app calls this every 30 s with a deadline; an answer means the page's main thread (where Ruffle
    // runs) is not stuck. Returns Ruffle's tick count, so the app can also see a player that stopped ticking.
    ping() { return rafTicks; },
    // The game's own logout (Game.logout: "%xt%zm%cmd%1%logout%"), so the server ends the session before the app
    // closes the sockets. Returns whether the game was connected.
    logout() {
      pendingLogin = null;
      const connected = call("isLoggedIn") === "true";
      if (connected) call("callGameFunction", "logout");
      emit("logout_requested", { connected });
      return connected;
    },
  };

  main().catch((e) => { emit("js_error", { msg: clip(e && e.message || e, 300) }); if (statusEl) statusEl.textContent = "Error: " + e; });
})();

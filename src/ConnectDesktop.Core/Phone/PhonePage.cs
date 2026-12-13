// Página do celular (Connect Desktop). Servida por PhoneServer em GET /. Contrato: PhoneContracts.cs.
// O player de vídeo segue a lógica de CastPlayerPage (controle de atraso, limpeza de buffer, reconexão).
namespace ConnectDesktop.Core.Phone;

internal static class PhonePage
{
    public static string Html() => """
<!DOCTYPE html>
<html lang="pt-BR">
<head>
<meta charset="utf-8">
<meta name="viewport" content="width=device-width, initial-scale=1, user-scalable=no">
<meta name="apple-mobile-web-app-capable" content="yes">
<meta name="theme-color" content="#0b0f14">
<link rel="manifest" href="/manifest.json">
<title>Connect Desktop</title>
<style>
*{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
html,body{margin:0;height:100%;background:#0b0f14;color:#e8edf3;font-family:system-ui,-apple-system,"Segoe UI",Roboto,sans-serif;overflow:hidden;overscroll-behavior:none;-webkit-user-select:none;user-select:none}
body{touch-action:manipulation}
button{font:inherit;color:#e8edf3;background:#1c2631;border:0;border-radius:12px;padding:12px 14px;min-height:50px;font-size:16px;touch-action:manipulation;cursor:pointer}
button:active{background:#2a3a4b}
button.on{background:#2b7cff;color:#fff}
button.big{background:#2b7cff;color:#fff;font-weight:600;font-size:18px;min-height:56px}
button.danger{background:#7a2a2a}
button:disabled{opacity:.35}
.hidden{display:none !important}
.screen{position:fixed;left:0;top:0;right:0;bottom:0;display:flex;flex-direction:column}
#login{align-items:center;justify-content:center;padding:24px}
.card{width:100%;max-width:380px;display:flex;flex-direction:column;gap:14px}
.card h1{margin:0;font-size:26px;text-align:center}
.card p{margin:0;text-align:center;color:#9fb0c3;font-size:15px}
.field{background:#151d27;color:#fff;border:1px solid #2a3a4b;border-radius:12px;padding:14px;font-size:18px;width:100%;outline:none;font-family:inherit}
.field:focus{border-color:#2b7cff}
#code{font-size:30px;letter-spacing:.35em;text-align:center}
.msg{min-height:22px;text-align:center;font-size:15px;color:#ffb4a8}
header{display:flex;align-items:center;gap:8px;padding:8px;background:#0f151d;flex:0 0 auto}
.tabs{display:flex;gap:8px;flex:1}
.tabs button{flex:1}
#dot{width:12px;height:12px;border-radius:50%;background:#c0392b;flex:0 0 auto}
#dot.ok{background:#27ae60}
header button.icon{min-height:44px;padding:8px 12px;font-size:14px}
#pcView,#tvView{flex:1;min-height:0;display:flex;flex-direction:column}
.stage{position:relative;flex:1;min-height:0;background:#000}
#video{position:absolute;left:0;top:0;width:100%;height:100%;object-fit:contain;background:#000}
#pcCanvas{position:absolute;left:0;top:0;width:100%;height:100%;object-fit:contain;background:#000}
.lat{position:absolute;right:6px;top:6px;z-index:2;background:rgba(0,0,0,.45);color:#9fe3a8;font:12px/1 system-ui,-apple-system,sans-serif;padding:4px 7px;border-radius:8px;min-width:12px;min-height:12px}
#touch{position:absolute;left:0;top:0;width:100%;height:100%;touch-action:none;-webkit-touch-callout:none;-webkit-user-select:none;user-select:none}
.over{position:absolute;left:0;right:0;top:40%;text-align:center;padding:16px;color:#ffd27a;pointer-events:none;font-size:16px}
.bar{display:flex;flex-wrap:wrap;gap:8px;padding:8px;background:#0f151d;flex:0 0 auto}
.bar button{flex:1 1 auto;min-width:64px}
#kbd{position:fixed;left:0;bottom:0;width:1px;height:1px;opacity:0;border:0;padding:0;font-size:16px}
#tvView{overflow-y:auto;overscroll-behavior:none}
#tvScreen{position:relative;width:100%;aspect-ratio:16/9;background:#000;flex:0 0 auto}
#tvImg{position:absolute;left:0;top:0;width:100%;height:100%;object-fit:contain}
#tvPad{position:relative;flex:0 0 auto;height:30vh;min-height:150px;margin:8px;border-radius:14px;background:#151d27;color:#5f7184;display:flex;align-items:center;justify-content:center;font-size:14px;touch-action:none;-webkit-touch-callout:none;user-select:none}
.remote{display:flex;flex-direction:column;gap:10px;padding:8px}
.row{display:flex;gap:8px}
.row>button{flex:1}
.row>.field{flex:1}
.dpad{display:grid;grid-template-columns:repeat(3,1fr);gap:8px}
.dpad button{min-height:64px;font-size:18px}
.blank{visibility:hidden}
</style>
</head>
<body>
<section id="login" class="screen">
  <div class="card">
    <h1>Connect Desktop</h1>
    <p>Digite o código de 6 dígitos que aparece no Connect Desktop do PC.</p>
    <input id="code" class="field" type="text" inputmode="numeric" autocomplete="one-time-code" maxlength="6" placeholder="000000">
    <input id="devName" class="field" type="text" maxlength="40" placeholder="Nome do aparelho">
    <button id="btnPair" class="big">Conectar</button>
    <div id="loginMsg" class="msg"></div>
  </div>
</section>

<section id="app" class="screen hidden">
  <header>
    <div class="tabs">
      <button id="tabPc" class="on">PC</button>
      <button id="tabTv" disabled>TV</button>
    </div>
    <span id="dot" title="Controle"></span>
    <button id="btnFull" class="icon hidden">Tela cheia</button>
  </header>

  <div id="pcView">
    <div class="stage">
      <video id="video" muted playsinline autoplay></video>
      <canvas id="pcCanvas" class="hidden"></canvas>
      <div id="touch"></div>
      <div id="lat" class="lat hidden" title="Atraso do vídeo (toque para alternar)"><span id="latTxt"></span></div>
      <div id="pcMsg" class="over hidden"></div>
    </div>
    <div class="bar">
      <button id="btnMode" class="on">Touchpad</button>
      <button id="btnKbd">Teclado</button>
      <button data-hid="41">Esc</button>
      <button data-hid="43">Tab</button>
      <button data-hid="227">Win</button>
      <button data-combo="226,43">Alt+Tab</button>
      <button data-combo="224,6">Ctrl+C</button>
      <button data-combo="224,25">Ctrl+V</button>
      <button data-combo="224,29">Ctrl+Z</button>
      <button data-hid="80">←</button>
      <button data-hid="82">↑</button>
      <button data-hid="81">↓</button>
      <button data-hid="79">→</button>
    </div>
    <input id="kbd" type="text" autocomplete="off" autocapitalize="off" autocorrect="off" spellcheck="false" tabindex="-1" aria-hidden="true">
  </div>

  <div id="tvView" class="hidden">
    <div id="tvScreen">
      <img id="tvImg" alt="Tela da TV">
      <div id="tvMsg" class="over hidden"></div>
    </div>
    <div id="tvPad">Touchpad da TV</div>
    <div class="remote">
      <div class="dpad">
        <span class="blank"></span><button data-tvbtn="Up">Cima</button><span class="blank"></span>
        <button data-tvbtn="Left">Esq</button><button data-tvbtn="Enter">OK</button><button data-tvbtn="Right">Dir</button>
        <span class="blank"></span><button data-tvbtn="Down">Baixo</button><span class="blank"></span>
      </div>
      <div class="row">
        <button data-tvbtn="Back">Voltar</button>
        <button data-tvbtn="Home">Início</button>
        <button data-tvbtn="Menu">Menu</button>
        <button data-tvbtn="Info">Info</button>
      </div>
      <div class="row">
        <button data-tvbtn="VolumeDown">Vol −</button>
        <button data-tvbtn="Mute">Mudo</button>
        <button data-tvbtn="VolumeUp">Vol +</button>
      </div>
      <div class="row">
        <button data-tvbtn="ChannelDown">Canal −</button>
        <button data-tvbtn="ChannelUp">Canal +</button>
      </div>
      <div class="row">
        <button data-tvbtn="Play">Play</button>
        <button data-tvbtn="Pause">Pause</button>
      </div>
      <div class="row">
        <input id="tvText" class="field" type="text" placeholder="Digite para a TV" autocomplete="off" autocapitalize="off" autocorrect="off" spellcheck="false">
      </div>
      <div class="row">
        <button id="btnTvEnter">Enter</button>
        <button id="btnTvDel">Apagar</button>
      </div>
      <div class="row">
        <button id="btnPower" class="danger">Desligar TV</button>
      </div>
    </div>
  </div>
</section>

<script>
(function () {
  'use strict';

  var TOKEN_KEY = 'cd_token';
  var NO_MSE = 'Seu navegador não toca vídeo ao vivo; o controle continua funcionando';
  var NO_TV = 'TV não disponível no PC';
  var SENT = '​';
  var WHEEL_SCALE = 4;        // 1 px de dedo = 4 unidades de roda (120 = um clique)
  var TV_SCROLL_SCALE = 0.1;  // 1 unidade de tvscroll a cada 10 px de dedo

  var token = localStorage.getItem(TOKEN_KEY) || '';
  var running = false, tvAvail = false, tab = 'pc';
  var ctl = null, ctlTimer = 0;
  var tvWs = null, tvTimer = 0, tvPrevUrl = '';
  var video = document.getElementById('video');
  var pcCanvas = document.getElementById('pcCanvas'), pcCtx = pcCanvas.getContext('2d');
  var pcWs = null, pcTimer = 0, ms = null, sb = null, pcQ = [], pcBlobUrl = '';
  var wcActive = false, wcBroken = false, wcDec = null, wcBuf = null, wcPos = 0, wcAvcC = null, wcLenSize = 4;
  var wcWaitKey = true, wcRecovering = false, wcLastTs = 0, wcLastRecv = 0, wcInterval = 16.7;
  var wcRecvAt = {}, wcRecvQ = [], wcPending = null, wcRaf = 0, wcLat = [], wcDrawn = 0, wcDropped = 0;
  var latOn = true;
  var pcStalls = 0, pcFrames = 0, pcLast = performance.now();
  var mmsStreaming = true; // false enquanto o ManagedMediaSource (iOS) pede para pausar o append

  function $(id) { return document.getElementById(id); }
  function each(sel, fn) {
    var list = document.querySelectorAll(sel);
    for (var i = 0; i < list.length; i++) fn(list[i]);
  }
  function enc(s) { return encodeURIComponent(s); }
  function wsUrl(path) { return (location.protocol === 'https:' ? 'wss:' : 'ws:') + '//' + location.host + path; }
  function clamp(v) { return v < 0 ? 0 : (v > 1 ? 1 : v); }
  function send(obj) {
    if (ctl && ctl.readyState === 1) { try { ctl.send(JSON.stringify(obj)); } catch (e) { } }
  }
  function setDot(on) { $('dot').classList.toggle('ok', !!on); }
  function defaultName() {
    var ua = navigator.userAgent || '';
    if (/iPad/.test(ua)) return 'iPad';
    if (/iPhone/.test(ua)) return 'iPhone';
    var m = ua.match(/Android[^;]*;\s*([^;)]+?)\s*(?:Build\/|\))/);
    if (m) return m[1];
    if (/Android/.test(ua)) return 'Android';
    return 'Celular';
  }

  // ---------- Telas ----------
  function showLogin() {
    $('app').classList.add('hidden');
    $('login').classList.remove('hidden');
    $('code').value = '';
    if (!$('devName').value) $('devName').value = defaultName();
  }
  function showApp() {
    $('login').classList.add('hidden');
    $('app').classList.remove('hidden');
  }
  function boot() {
    if (!token) { showLogin(); return; }
    showApp();
    showTab('pc');
    checkMe();
  }
  function logout(msg) {
    token = '';
    try { localStorage.removeItem(TOKEN_KEY); } catch (e) { }
    running = false;
    clearTimeout(ctlTimer);
    var c = ctl; ctl = null;
    if (c) { c.onclose = null; try { c.close(); } catch (e) { } }
    closePc();
    closeTv();
    setDot(false);
    setTv(false);
    showLogin();
    $('loginMsg').textContent = msg || '';
  }

  // ---------- Login ----------
  function pair() {
    var code = $('code').value.replace(/\D/g, '');
    var name = $('devName').value.trim() || defaultName();
    if (code.length !== 6) { $('loginMsg').textContent = 'Digite os 6 dígitos'; return; }
    var btn = $('btnPair');
    btn.disabled = true;
    $('loginMsg').textContent = '';
    fetch('/api/pair', {
      method: 'POST',
      headers: { 'Content-Type': 'application/json' },
      body: JSON.stringify({ code: code, name: name })
    }).then(function (r) {
      if (r.status === 200) {
        return r.json().then(function (j) {
          if (!j || !j.token) { $('loginMsg').textContent = 'Erro ao conectar'; return; }
          token = j.token;
          try { localStorage.setItem(TOKEN_KEY, token); } catch (e) { }
          boot();
        });
      }
      if (r.status === 401) { $('loginMsg').textContent = 'Código errado'; return; }
      if (r.status === 429) {
        return r.json().catch(function () { return {}; }).then(function (j) {
          $('loginMsg').textContent = 'Muitas tentativas, espere ' + ((j && j.retryAfter) || 60) + ' s';
        });
      }
      $('loginMsg').textContent = 'Erro ao conectar (' + r.status + ')';
    }).catch(function () {
      $('loginMsg').textContent = 'Sem conexão com o PC. Confira se o celular está na mesma rede.';
    }).then(function () {
      btn.disabled = false;
    });
  }

  // Confere o token. 401 → apaga o token e volta ao login. Erro de rede → tenta de novo em 3 s.
  function checkMe() {
    if (!token) return;
    fetch('/api/me?token=' + enc(token), { cache: 'no-store' }).then(function (r) {
      if (r.status === 401) { logout('Sessão expirada. Digite o código de novo.'); return null; }
      if (!r.ok) throw new Error('http ' + r.status);
      return r.json();
    }).then(function (me) {
      if (!me || !token) return;
      setTv(!!me.tv);
      if (!running) {
        running = true;
        startPc();
        connectCtl();
      }
    }).catch(function () {
      if (token) setTimeout(checkMe, 3000);
    });
  }

  // ---------- Abas ----------
  function showTab(name) {
    tab = name;
    $('tabPc').classList.toggle('on', name === 'pc');
    $('tabTv').classList.toggle('on', name === 'tv');
    $('pcView').classList.toggle('hidden', name !== 'pc');
    $('tvView').classList.toggle('hidden', name !== 'tv');
    if (name === 'tv') {
      if (tvAvail) { showTvMsg(''); openTv(); }
      else { closeTv(); showTvMsg(NO_TV); }
    } else {
      closeTv();
    }
  }
  function setTv(on) {
    tvAvail = !!on;
    $('tabTv').disabled = !tvAvail;
    if (tab === 'tv') showTab('tv');
  }
  function showPcMsg(text) {
    var m = $('pcMsg');
    m.textContent = text || '';
    m.classList.toggle('hidden', !text);
  }
  function showTvMsg(text) {
    var m = $('tvMsg');
    m.textContent = text || '';
    m.classList.toggle('hidden', !text);
  }

  // ---------- Controle (/ws/ctl) ----------
  function connectCtl() {
    clearTimeout(ctlTimer);
    if (!running) return;
    var ws = new WebSocket(wsUrl('/ws/ctl?token=' + enc(token)));
    ctl = ws;
    ws.onopen = function () { setDot(true); };
    ws.onmessage = function (e) {
      var m;
      try { m = JSON.parse(e.data); } catch (x) { return; }
      if (!m) return;
      if (m.t === 'hello') setTv(!!m.tv);
      else if (m.t === 'tv') setTv(!!m.on);
      else if (m.t === 'notv') showTvMsg('TV não conectada');
    };
    ws.onclose = function () {
      if (ctl === ws) ctl = null;
      setDot(false);
      if (running) ctlTimer = setTimeout(verifyAndConnect, 2000);
    };
  }
  function verifyAndConnect() {
    if (!running) return;
    fetch('/api/me?token=' + enc(token), { cache: 'no-store' }).then(function (r) {
      if (r.status === 401) { logout('Sessão expirada. Digite o código de novo.'); return; }
      connectCtl();
    }).catch(function () {
      if (running) connectCtl();
    });
  }

  // ---------- Vídeo do PC (/ws/pc, MSE) ----------
  function noVideo() {
    video.classList.add('hidden');
    showPcMsg(NO_MSE);
  }
  function startPc() {
    closePc();
    if (canWebCodecs()) { startWc(); return; }
    startMse();
  }
  function startMse() {
    var MS = window.ManagedMediaSource || window.MediaSource;
    if (!MS) { noVideo(); return; }
    video.classList.remove('hidden');
    showPcMsg('');
    pcQ = [];
    sb = null;
    mmsStreaming = true;
    var src = new MS();
    ms = src;
    if (window.ManagedMediaSource) {
      video.disableRemotePlayback = true;
      video.srcObject = src;
      // iOS: o navegador pede para parar (endstreaming) e retomar (startstreaming) o append.
      src.addEventListener('startstreaming', function () {
        if (src !== ms) return;
        mmsStreaming = true;
        pump();
      });
      src.addEventListener('endstreaming', function () {
        if (src !== ms) return;
        mmsStreaming = false;
      });
    } else {
      if (pcBlobUrl) URL.revokeObjectURL(pcBlobUrl);
      pcBlobUrl = URL.createObjectURL(src);
      video.src = pcBlobUrl;
    }
    src.addEventListener('sourceopen', function () { onSourceOpen(src); });
  }
  function onSourceOpen(src) {
    if (src !== ms) return;
    try {
      sb = src.addSourceBuffer('video/mp4; codecs="avc1.64002A"');
    } catch (e) {
      noVideo();
      return;
    }
    sb.mode = 'segments';
    sb.addEventListener('updateend', pump);
    connectPc();
  }
  function connectPc() {
    var ws = new WebSocket(wsUrl('/ws/pc?token=' + enc(token) + '&q=1080p60'));
    ws.binaryType = 'arraybuffer';
    pcWs = ws;
    ws.onmessage = function (e) {
      if (typeof e.data === 'string') return;
      if (wcActive) { wcFeed(e.data); return; }
      pcQ.push(e.data);
      pump();
    };
    ws.onclose = function () {
      if (pcWs === ws) {
        pcWs = null;
        if (running) pcTimer = setTimeout(startPc, 2000);
      }
    };
  }
  function closePc() {
    clearTimeout(pcTimer);
    var ws = pcWs; pcWs = null;
    if (ws) { ws.onclose = null; ws.onmessage = null; try { ws.close(); } catch (e) { } }
    ms = null;
    sb = null;
    pcQ = [];
    wcReset();
    pcCanvas.classList.add('hidden');
    $('lat').classList.add('hidden');
  }
  function pump() {
    if (!sb || sb.updating || !pcQ.length || !mmsStreaming) return;
    var n = 0, i, b, off = 0;
    for (i = 0; i < pcQ.length; i++) n += pcQ[i].byteLength;
    b = new Uint8Array(n);
    for (i = 0; i < pcQ.length; i++) {
      b.set(new Uint8Array(pcQ[i]), off);
      off += pcQ[i].byteLength;
    }
    pcQ = [];
    try { sb.appendBuffer(b); } catch (e) { }
  }
  video.addEventListener('waiting', function () { pcStalls++; });
  // Controle de atraso (igual ao CastPlayerPage) e estatísticas a cada 1 s.
  setInterval(function () {
    if (wcActive) { wcStats(); return; }
    var lag = 0;
    if (sb && video.buffered.length) {
      var end = video.buffered.end(video.buffered.length - 1);
      lag = end - video.currentTime;
      if (lag > 2.0) video.currentTime = end - 0.3;
      else if (lag > 0.4) video.playbackRate = 1.15;
      else if (lag > 0.2) video.playbackRate = 1.05;
      else video.playbackRate = 1.0;
      if (video.paused) {
        var p = video.play();
        if (p && p.catch) p.catch(function () { });
      }
      if (video.buffered.start(0) < video.currentTime - 10) {
        try { if (!sb.updating) sb.remove(0, video.currentTime - 5); } catch (e) { }
      }
    }
    var now = performance.now(), tf = video.webkitDecodedFrameCount || 0, df = video.webkitDroppedFrameCount || 0;
    var fps = (tf - pcFrames) * 1000 / (now - pcLast);
    pcFrames = tf;
    pcLast = now;
    if (pcWs && pcWs.readyState === 1) {
      try {
        pcWs.send(JSON.stringify({
          fps: Math.round(fps),
          bufferMs: Math.round(lag * 1000),
          dropped: df,
          stalls: pcStalls,
          width: video.videoWidth,
          height: video.videoHeight
        }));
      } catch (e) { }
    }
  }, 1000);

  // ---------- Vídeo do PC com WebCodecs (baixa latência) ----------
  // O /ws/pc envia o fMP4 em pedaços de tamanho qualquer: junta os bytes, separa as caixas e
  // decodifica cada mdat (um quadro AVCC). Sem WebCodecs, ou se o decoder falhar duas vezes, usa o MSE.
  function canWebCodecs() {
    return !wcBroken && 'VideoDecoder' in window && 'EncodedVideoChunk' in window;
  }
  function be32(u, p) { return u[p] * 16777216 + (u[p + 1] << 16) + (u[p + 2] << 8) + u[p + 3]; }
  function str4(u, p) { return String.fromCharCode(u[p], u[p + 1], u[p + 2], u[p + 3]); }
  function hex2(n) { return ('0' + n.toString(16)).slice(-2).toUpperCase(); }
  // Acha a caixa "type" entre s e e (conteúdo da caixa pai). Devolve {s, e} do conteúdo ou null.
  function findBox(u, s, e, type) {
    var p = s, size, hdr;
    while (p + 8 <= e) {
      size = be32(u, p);
      hdr = 8;
      if (size === 1) { size = be32(u, p + 8) * 4294967296 + be32(u, p + 12); hdr = 16; }
      if (size < hdr || p + size > e) return null;
      if (str4(u, p + 4) === type) return { s: p + hdr, e: p + size };
      p += size;
    }
    return null;
  }
  // moov > trak > mdia > minf > stbl > stsd > avc1 > avcC. Devolve o avcC (sem cabeçalho) ou null.
  function findAvcC(moov, hdr) {
    var trak = findBox(moov, hdr, moov.length, 'trak');
    var mdia = trak && findBox(moov, trak.s, trak.e, 'mdia');
    var minf = mdia && findBox(moov, mdia.s, mdia.e, 'minf');
    var stbl = minf && findBox(moov, minf.s, minf.e, 'stbl');
    var stsd = stbl && findBox(moov, stbl.s, stbl.e, 'stsd');
    var avc1 = stsd && findBox(moov, stsd.s + 8, stsd.e, 'avc1');
    var avcC = avc1 && findBox(moov, avc1.s + 78, avc1.e, 'avcC');
    return avcC ? moov.slice(avcC.s, avcC.e) : null;
  }
  // Amostra AVCC: procura um NAL do tipo 5 (IDR).
  function wcIsKey(d) {
    var p = 0, n, k;
    while (p + wcLenSize <= d.length) {
      n = 0;
      for (k = 0; k < wcLenSize; k++) n = n * 256 + d[p + k];
      p += wcLenSize;
      if (p >= d.length) break;
      if ((d[p] & 31) === 5) return true;
      p += n;
    }
    return false;
  }
  function wcConfig(avcC) {
    return {
      codec: 'avc1.' + hex2(avcC[1]) + hex2(avcC[2]) + hex2(avcC[3]),
      description: avcC,
      optimizeForLatency: true,
      hardwareAcceleration: 'prefer-hardware'
    };
  }
  function startWc() {
    wcActive = true;
    pcLast = performance.now();
    showPcMsg('');
    video.classList.add('hidden');
    pcCanvas.classList.remove('hidden');
    $('lat').classList.remove('hidden');
    connectPc();
  }
  function wcReset() {
    var d = wcDec;
    wcDec = null;
    if (d) { try { d.close(); } catch (e) { } }
    if (wcPending) { wcPending.frame.close(); wcPending = null; }
    if (wcRaf) { cancelAnimationFrame(wcRaf); wcRaf = 0; }
    wcActive = false;
    wcBuf = null;
    wcPos = 0;
    wcAvcC = null;
    wcWaitKey = true;
    wcRecovering = false;
    wcLastTs = 0;
    wcLastRecv = 0;
    wcRecvAt = {};
    wcRecvQ = [];
    wcLat = [];
    wcDrawn = 0;
    wcDropped = 0;
  }
  function wcFallback() {
    wcBroken = true;
    closePc();
    startPc();
  }
  function wcError() {
    wcDec = null;     // depois de um erro o decoder fica fechado
    wcWaitKey = true;  // reconfigura no próximo key
    if (wcRecovering) { wcFallback(); return; }
    wcRecovering = true;
  }
  function wcOpen() {
    var dec = null;
    try {
      dec = new VideoDecoder({
        output: function (frame) { wcOnFrame(dec, frame); },
        error: function () { if (dec === wcDec) wcError(); }
      });
      dec.configure(wcConfig(wcAvcC));
      wcDec = dec;
    } catch (e) {
      if (dec) { try { dec.close(); } catch (x) { } }
      wcError();
    }
  }
  function wcOnFrame(dec, frame) {
    if (dec !== wcDec || !wcActive) { frame.close(); return; }
    wcRecovering = false;
    var t0 = wcRecvAt[frame.timestamp];
    if (t0 !== undefined) delete wcRecvAt[frame.timestamp];
    // Fila = quadros ainda no decoder x intervalo médio entre quadros recebidos.
    var q = dec.decodeQueueSize * wcInterval;
    if (wcPending) wcPending.frame.close();
    wcPending = { frame: frame, t0: t0 === undefined ? performance.now() : t0, q: q };
    if (!wcRaf) wcRaf = requestAnimationFrame(wcDraw);
  }
  // Desenha só o quadro mais recente, no próximo frame da tela.
  function wcDraw() {
    wcRaf = 0;
    var p = wcPending;
    wcPending = null;
    if (!p) return;
    var f = p.frame;
    try {
      if (pcCanvas.width !== f.displayWidth || pcCanvas.height !== f.displayHeight) {
        pcCanvas.width = f.displayWidth;
        pcCanvas.height = f.displayHeight;
      }
      pcCtx.drawImage(f, 0, 0, pcCanvas.width, pcCanvas.height);
    } catch (e) { }
    f.close();
    wcDrawn++;
    wcLat.push(performance.now() - p.t0 + p.q);
    if (wcLat.length > 240) wcLat.shift();
  }
  function wcSample(data, key) {
    var now = performance.now();
    if (key) wcWaitKey = false;
    if (key && !wcDec && wcAvcC) wcOpen();
    if (!wcActive) return;
    if (!wcDec || wcWaitKey) { wcDropped++; return; }
    if (!key && wcDec.decodeQueueSize > 2) { wcWaitKey = true; wcDropped++; return; }
    if (wcLastRecv) wcInterval = wcInterval * 0.9 + Math.min(now - wcLastRecv, 100) * 0.1;
    wcLastRecv = now;
    var ts = Math.max(Math.round(now * 1000), wcLastTs + 1);
    wcLastTs = ts;
    wcRecvAt[ts] = now;
    wcRecvQ.push(ts);
    if (wcRecvQ.length > 64) delete wcRecvAt[wcRecvQ.shift()];
    try {
      wcDec.decode(new EncodedVideoChunk({ type: key ? 'key' : 'delta', timestamp: ts, data: data }));
    } catch (e) {
      wcError();
    }
  }
  function wcBox(type, box, hdr) {
    if (type === 'moov') {
      var avcC = findAvcC(box, hdr);
      if (avcC && avcC.length > 4) { wcAvcC = avcC; wcLenSize = (avcC[4] & 3) + 1; }
    } else if (type === 'mdat') {
      if (!wcAvcC) return;
      var data = box.subarray(hdr);
      wcSample(data, wcIsKey(data));
    }
  }
  // Junta o pedaço recebido ao que sobrou e separa as caixas completas.
  function wcFeed(buf) {
    if (!wcActive) return;
    var add = new Uint8Array(buf);
    var rest = wcBuf ? wcBuf.length - wcPos : 0;
    var nb = new Uint8Array(rest + add.length);
    if (rest) nb.set(wcBuf.subarray(wcPos), 0);
    nb.set(add, rest);
    wcBuf = nb;
    wcPos = 0;
    for (;;) {
      var n = wcBuf.length - wcPos;
      if (n < 8) break;
      var size = be32(wcBuf, wcPos), hdr = 8;
      if (size === 1) {
        if (n < 16) break;
        size = be32(wcBuf, wcPos + 8) * 4294967296 + be32(wcBuf, wcPos + 12);
        hdr = 16;
      }
      if (size < hdr) {
        // Fluxo fora de formato: fecha a conexão; a reconexão recomeça do init.
        wcBuf = null;
        wcPos = 0;
        if (pcWs) { try { pcWs.close(); } catch (e) { } }
        return;
      }
      if (n < size) break;
      var type = str4(wcBuf, wcPos + 4);
      wcBox(type, wcBuf.subarray(wcPos, wcPos + size), hdr);
      wcPos += size;
    }
  }
  function wcStats() {
    var now = performance.now(), qps = wcDrawn * 1000 / Math.max(1, now - pcLast), avg = 0, i;
    for (i = 0; i < wcLat.length; i++) avg += wcLat[i];
    avg = wcLat.length ? avg / wcLat.length : 0;
    pcLast = now;
    wcDrawn = 0;
    wcLat = [];
    $('latTxt').textContent = Math.round(avg) + ' ms · ' + Math.round(qps) + ' qps';
    if (pcWs && pcWs.readyState === 1) {
      try {
        pcWs.send(JSON.stringify({
          fps: Math.round(qps),
          bufferMs: Math.round(avg),
          dropped: wcDropped,
          stalls: pcStalls,
          width: pcCanvas.width,
          height: pcCanvas.height
        }));
      } catch (e) { }
    }
  }
  $('lat').addEventListener('click', function () {
    latOn = !latOn;
    $('latTxt').classList.toggle('hidden', !latOn);
  });

  // ---------- Tela da TV (/ws/tv, JPEG) ----------
  function openTv() {
    closeTv();
    if (!tvAvail || tab !== 'tv' || !running) return;
    var ws = new WebSocket(wsUrl('/ws/tv?token=' + enc(token)));
    ws.binaryType = 'arraybuffer';
    tvWs = ws;
    ws.onmessage = function (e) {
      if (typeof e.data === 'string') {
        var m;
        try { m = JSON.parse(e.data); } catch (x) { return; }
        if (m && m.t === 'notv') showTvMsg('TV não conectada');
        return;
      }
      var url = URL.createObjectURL(new Blob([e.data], { type: 'image/jpeg' }));
      var img = $('tvImg');
      img.onload = function () {
        if (tvPrevUrl) URL.revokeObjectURL(tvPrevUrl);
        tvPrevUrl = url;
        showTvMsg('');
        nextFrame(ws);
      };
      img.onerror = function () {
        URL.revokeObjectURL(url);
        nextFrame(ws);
      };
      img.src = url;
    };
    ws.onclose = function () {
      if (tvWs === ws) {
        tvWs = null;
        if (tab === 'tv' && tvAvail) tvTimer = setTimeout(openTv, 2000);
      }
    };
  }
  function nextFrame(ws) {
    if (ws.readyState === 1) { try { ws.send('next'); } catch (e) { } }
  }
  function closeTv() {
    clearTimeout(tvTimer);
    var ws = tvWs; tvWs = null;
    if (ws) { ws.onclose = null; ws.onmessage = null; try { ws.close(); } catch (e) { } }
  }

  // ---------- Coordenadas do vídeo (object-fit: contain) ----------
  function normVideo(cx, cy) {
    var r = $('touch').getBoundingClientRect();
    if (!r.width || !r.height) return { x: 0.5, y: 0.5 };
    var vw = (wcActive ? pcCanvas.width : video.videoWidth) || r.width;
    var vh = (wcActive ? pcCanvas.height : video.videoHeight) || r.height;
    var s = Math.min(r.width / vw, r.height / vh), dw = vw * s, dh = vh * s;
    var ox = r.left + (r.width - dw) / 2, oy = r.top + (r.height - dh) / 2;
    return { x: clamp((cx - ox) / dw), y: clamp((cy - oy) / dh) };
  }

  // ---------- Área de toque (touchpad e toque direto) ----------
  // o.pc: ações de PC (duplo toque, segurar = direito, 2 dedos = direito, 3 dedos = meio, toque-e-arrasta)
  // o.direct: toque direto (abs); o.norm(touch) → {x,y}; o.ws: escala da roda; o.move/o.wheel/o.abs/o.click/o.down
  function attachPad(el, o) {
    var g = null, pend = null, raf = 0, mx = 0, my = 0, wx = 0, wy = 0, pAbs = null;

    function dbl() { return o.pc && !o.direct; }
    function dist(ax, ay, bx, by) { return Math.hypot(ax - bx, ay - by); }
    function avg(list) {
      var x = 0, y = 0, i;
      for (i = 0; i < list.length; i++) { x += list[i].clientX; y += list[i].clientY; }
      return { x: x / list.length, y: y / list.length };
    }
    function flush() {
      raf = 0;
      if (pAbs) { o.abs(pAbs.x, pAbs.y); pAbs = null; }
      var ix = Math.trunc(mx), iy = Math.trunc(my);
      mx -= ix; my -= iy;
      if (ix || iy) o.move(ix, iy);
      var jx = Math.trunc(wx), jy = Math.trunc(wy);
      wx -= jx; wy -= jy;
      if (jx || jy) o.wheel(jx, jy);
    }
    function queue() { if (!raf) raf = requestAnimationFrame(flush); }
    function flushNow() { if (raf) { cancelAnimationFrame(raf); raf = 0; } flush(); }
    function clickNow(b, n) { flushNow(); o.click(b, n); }
    function btnNow(b, d) { flushNow(); if (o.down) o.down(b, d); }
    function cancelLong() { if (g && g.lp) { clearTimeout(g.lp); g.lp = 0; } }
    function clearPend() { if (pend) { clearTimeout(pend.timer); pend = null; } }
    function startLong() {
      g.lp = setTimeout(function () {
        g.lp = 0;
        if (!g || g.dragging) return;
        g.longFired = true;
        if (navigator.vibrate) navigator.vibrate(30);
        clickNow('right', 1);
      }, 500);
    }

    el.addEventListener('touchstart', function (e) {
      e.preventDefault();
      var n = e.touches.length, t, a, second = false, p, tn = performance.now();
      if (n === 1) {
        t = e.touches[0];
        if (pend) {
          second = dist(pend.x, pend.y, t.clientX, t.clientY) < 40 && tn - pend.time < 260;
          clearPend();
          if (!second) clickNow('left', 1);
        }
        g = {
          t0: tn, x0: t.clientX, y0: t.clientY, lx: t.clientX, ly: t.clientY, lt: tn,
          maxD: 0, maxN: 1, second: second, dragging: false, longFired: false, lp: 0,
          ax: 0, ay: 0, ax0: 0, ay0: 0, aMax: 0
        };
        if (o.direct) { p = o.norm(t); o.abs(p.x, p.y); }
        if (o.pc && !second) startLong();
      } else if (g) {
        cancelLong();
        if (g.dragging) { g.dragging = false; btnNow('left', false); }
        g.maxN = Math.max(g.maxN, n);
        a = avg(e.touches);
        g.ax = g.ax0 = a.x;
        g.ay = g.ay0 = a.y;
        g.aMax = 0;
      }
    }, { passive: false });

    el.addEventListener('touchmove', function (e) {
      e.preventDefault();
      if (!g) return;
      var n = e.touches.length, t, a, dx, dy, tn, tm, sp, f;
      if (g.maxN === 1 && n === 1) {
        t = e.touches[0];
        tn = performance.now();
        dx = t.clientX - g.lx;
        dy = t.clientY - g.ly;
        tm = Math.max(1, tn - g.lt);
        g.lx = t.clientX;
        g.ly = t.clientY;
        g.lt = tn;
        g.maxD = Math.max(g.maxD, dist(t.clientX, t.clientY, g.x0, g.y0));
        if (g.maxD > 10) cancelLong();
        if (o.direct) {
          if (!g.dragging && o.down && g.maxD > 10 && !g.longFired) { g.dragging = true; btnNow('left', true); }
          if (g.dragging) { pAbs = o.norm(t); queue(); }
        } else {
          if (dbl() && g.second && !g.dragging && o.down && g.maxD > 10) { g.dragging = true; btnNow('left', true); }
          sp = Math.hypot(dx, dy) / tm;
          f = 1.5 + (sp > 1 ? Math.min(1.5, sp - 1) : 0);
          mx += dx * f;
          my += dy * f;
          queue();
        }
      } else if (n >= 2) {
        a = avg(e.touches);
        g.maxN = Math.max(g.maxN, n);
        wx += (a.x - g.ax) * o.ws;
        wy += (a.y - g.ay) * o.ws;
        g.ax = a.x;
        g.ay = a.y;
        g.aMax = Math.max(g.aMax, dist(a.x, a.y, g.ax0, g.ay0));
        queue();
      }
    }, { passive: false });

    el.addEventListener('touchend', function (e) {
      e.preventDefault();
      if (!g) return;
      var r, cur, dur, p;
      if (e.touches.length > 0) {
        if (g.maxN > 1) { r = avg(e.touches); g.ax = r.x; g.ay = r.y; }
        return;
      }
      cancelLong();
      cur = g;
      dur = performance.now() - cur.t0;
      g = null;
      if (cur.dragging) { btnNow('left', false); return; }
      if (cur.longFired) return;
      if (cur.maxN === 1) {
        if (cur.maxD >= 10) return;
        if (cur.second) { clickNow('left', 2); return; }
        if (dur >= 200) return;
        if (!dbl()) { clickNow('left', 1); return; }
        p = { time: performance.now(), x: cur.x0, y: cur.y0, timer: 0 };
        p.timer = setTimeout(function () {
          if (pend === p) { pend = null; clickNow('left', 1); }
        }, 260);
        pend = p;
        return;
      }
      if (cur.aMax >= 10 || !o.pc) return;
      if (cur.maxN === 2) clickNow('right', 1);
      else if (cur.maxN >= 3) clickNow('middle', 1);
    }, { passive: false });

    el.addEventListener('touchcancel', function () {
      if (!g) return;
      cancelLong();
      var cur = g;
      g = null;
      if (cur.dragging) btnNow('left', false);
    }, { passive: false });
  }

  var pcOpts = {
    pc: true,
    direct: false,
    ws: WHEEL_SCALE,
    norm: function (t) { return normVideo(t.clientX, t.clientY); },
    move: function (dx, dy) { send({ t: 'move', dx: dx, dy: dy }); },
    abs: function (x, y) { send({ t: 'abs', x: x, y: y }); },
    wheel: function (dx, dy) { send({ t: 'wheel', dx: dx, dy: dy }); },
    click: function (b, n) { send({ t: 'click', b: b, n: n }); },
    down: function (b, d) { send({ t: 'btn', b: b, down: d }); }
  };
  attachPad($('touch'), pcOpts);

  var tvOpts = {
    pc: false,
    direct: false,
    ws: TV_SCROLL_SCALE,
    norm: null,
    abs: null,
    down: null,
    move: function (dx, dy) { send({ t: 'tvmove', dx: dx, dy: dy }); },
    wheel: function (dx, dy) { send({ t: 'tvscroll', dx: dx, dy: dy }); },
    click: function () { send({ t: 'tvclick' }); }
  };
  attachPad($('tvPad'), tvOpts);

  // ---------- Texto: campo com marcador invisível (detecta Backspace no iOS e Android) ----------
  function textSync(input, onText, onDel) {
    input.value = SENT;
    input.addEventListener('input', function (e) {
      if (e.isComposing) return;
      var cur = input.value;
      var added = cur.split(SENT).join('');
      if (added) onText(added);
      else if (cur.length === 0) onDel(1);
      input.value = SENT;
    });
  }

  // ---------- Teclado e botões do PC ----------
  function sendKey(hid) {
    send({ t: 'key', hid: hid, down: true });
    send({ t: 'key', hid: hid, down: false });
  }
  var kbd = $('kbd');
  textSync(kbd, function (s) { send({ t: 'text', s: s }); },
    function (n) { for (var i = 0; i < n; i++) sendKey(42); });
  kbd.addEventListener('keydown', function (e) {
    if (e.key === 'Enter') { e.preventDefault(); sendKey(40); }
  });
  kbd.addEventListener('blur', function () { $('btnKbd').classList.remove('on'); });
  $('btnKbd').addEventListener('click', function () {
    if (document.activeElement === kbd) { kbd.blur(); return; }
    kbd.value = SENT;
    kbd.focus();
    $('btnKbd').classList.add('on');
  });
  $('btnMode').addEventListener('click', function () {
    pcOpts.direct = !pcOpts.direct;
    $('btnMode').textContent = pcOpts.direct ? 'Toque direto' : 'Touchpad';
  });
  each('[data-hid]', function (b) {
    var h = Number(b.getAttribute('data-hid'));
    b.addEventListener('click', function () { sendKey(h); });
  });
  each('[data-combo]', function (b) {
    var hs = b.getAttribute('data-combo').split(',').map(Number);
    b.addEventListener('click', function () { send({ t: 'combo', hids: hs }); });
  });

  // ---------- Controle remoto da TV ----------
  var tvText = $('tvText');
  textSync(tvText, function (s) { send({ t: 'tvtext', s: s }); },
    function (n) { send({ t: 'tvdel', n: n }); });
  tvText.addEventListener('keydown', function (e) {
    if (e.key === 'Enter') { e.preventDefault(); send({ t: 'tventer' }); }
  });
  $('btnTvEnter').addEventListener('click', function () { send({ t: 'tventer' }); });
  $('btnTvDel').addEventListener('click', function () { send({ t: 'tvdel', n: 1 }); });
  $('btnPower').addEventListener('click', function () {
    if (window.confirm('Desligar a TV?')) send({ t: 'tvpower' });
  });
  each('[data-tvbtn]', function (b) {
    var name = b.getAttribute('data-tvbtn');
    b.addEventListener('click', function () { send({ t: 'tvbtn', name: name }); });
  });

  // ---------- Abas, tela cheia, login ----------
  $('tabPc').addEventListener('click', function () { showTab('pc'); });
  $('tabTv').addEventListener('click', function () { showTab('tv'); });

  if (!document.documentElement.requestFullscreen) {
    $('btnFull').classList.add('hidden');
  } else {
    $('btnFull').classList.remove('hidden');
    $('btnFull').addEventListener('click', function () {
      if (document.fullscreenElement) {
        if (document.exitFullscreen) document.exitFullscreen();
      } else {
        var p = document.documentElement.requestFullscreen();
        if (p && p.catch) p.catch(function () { });
      }
    });
  }

  $('code').addEventListener('input', function () {
    this.value = this.value.replace(/\D/g, '').slice(0, 6);
  });
  $('code').addEventListener('keydown', function (e) {
    if (e.key === 'Enter') pair();
  });
  $('btnPair').addEventListener('click', pair);

  document.addEventListener('contextmenu', function (e) { e.preventDefault(); });
  document.addEventListener('gesturestart', function (e) { e.preventDefault(); });
  document.addEventListener('gesturechange', function (e) { e.preventDefault(); });

  boot();
})();
</script>
</body>
</html>
""";
}

using System.Net;

namespace ConnectDesktop.Core.Cast;

/// <summary>Página do player que roda no navegador da TV: MediaSource + WebSocket, com controle de atraso e relatório de estatísticas.</summary>
internal static class CastPlayerPage
{
    private const string Template = """
<!doctype html>
<html>
<head>
<meta charset="utf-8">
<title>{{TITLE}}</title>
</head>
<body style="margin:0;background:#000;overflow:hidden">
<video id="v" muted autoplay playsinline style="position:fixed;left:0;top:0;width:100vw;height:100vh;object-fit:contain;background:#000"></video>
<div id="off" style="display:none;position:fixed;left:0;top:0;width:100vw;height:100vh;align-items:center;justify-content:center;color:#fff;background:#000;font:32px sans-serif">Transmissão encerrada</div>
<script>
var v = document.getElementById('v');
var off = document.getElementById('off');
var ws = null, ms = null, sb = null, q = [];
var stalls = 0, frames = 0, last = performance.now();

v.addEventListener('waiting', function () { stalls++; });

function start() {
  q = [];
  sb = null;
  ms = new MediaSource();
  v.src = URL.createObjectURL(ms);
  ms.addEventListener('sourceopen', onSourceOpen);
}

function onSourceOpen() {
  sb = ms.addSourceBuffer('video/mp4; codecs="avc1.64002A"');
  sb.mode = 'segments';
  sb.addEventListener('updateend', pump);
  ws = new WebSocket('ws://' + location.host + '/ws');
  ws.binaryType = 'arraybuffer';
  ws.onopen = function () { off.style.display = 'none'; };
  ws.onmessage = function (e) {
    if (typeof e.data === 'string') return;
    q.push(e.data);
    pump();
  };
  ws.onclose = function () {
    off.style.display = 'flex';
    setTimeout(start, 2000);
  };
}

function pump() {
  if (!sb || sb.updating || !q.length) return;
  var n = 0, i;
  for (i = 0; i < q.length; i++) n += q[i].byteLength;
  var b = new Uint8Array(n), o = 0;
  for (i = 0; i < q.length; i++) {
    b.set(new Uint8Array(q[i]), o);
    o += q[i].byteLength;
  }
  q = [];
  try { sb.appendBuffer(b); } catch (e) { }
}

// Controle de atraso a cada 100 ms: alvo de 50 ms de atraso.
var lag = 0;
setInterval(function () {
  if (!sb || !v.buffered.length) return;
  var end = v.buffered.end(v.buffered.length - 1);
  lag = end - v.currentTime;
  if (lag > 0.5) { v.currentTime = end - 0.05; }
  else if (lag > 0.12) { v.playbackRate = 1.25; }
  else if (lag > 0.06) { v.playbackRate = 1.1; }
  else { v.playbackRate = 1.0; }
  if (v.paused) {
    var p = v.play();
    if (p && p.catch) p.catch(function () { });
  }
  var start = v.buffered.start(0);
  if (v.currentTime - start > 3 && !sb.updating) {
    try { sb.remove(start, v.currentTime - 1); } catch (e) { }
  }
}, 100);

// Estatísticas a cada 1 s.
setInterval(function () {
  var now = performance.now(), tf = v.webkitDecodedFrameCount || 0, df = v.webkitDroppedFrameCount || 0;
  var fps = (tf - frames) * 1000 / (now - last);
  frames = tf;
  last = now;
  if (ws && ws.readyState === 1) {
    try {
      ws.send(JSON.stringify({
        fps: Math.round(fps),
        bufferMs: Math.round(lag * 1000),
        dropped: df,
        stalls: stalls,
        width: v.videoWidth,
        height: v.videoHeight
      }));
    } catch (e) { }
  }
}, 1000);

start();
</script>
</body>
</html>
""";

    /// <summary>HTML do player para o preset informado.</summary>
    public static string Html(CastPreset p) =>
        Template.Replace("{{TITLE}}", WebUtility.HtmlEncode("Connect Desktop " + p.Id));
}

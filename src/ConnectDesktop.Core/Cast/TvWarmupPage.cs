using System.Globalization;

namespace ConnectDesktop.Core.Cast;

/// <summary>
/// Página da função "Aquecer a TV" que roda no navegador da TV: fundo claro que muda devagar (sem piscar),
/// contagem regressiva sincronizada com "/status" e parada total quando o tempo acaba ou o servidor some.
/// </summary>
internal static class TvWarmupPage
{
    private const string Template = """
<!doctype html>
<html lang="pt-BR">
<head>
<meta charset="utf-8">
<title>Aquecer a TV</title>
<style>
html, body { margin: 0; padding: 0; width: 100%; height: 100%; overflow: hidden; }
* { cursor: none !important; }
body { background-color: #ffffff; transition: background-color 8s ease-in-out; }
#aviso { position: fixed; font: 14px sans-serif; color: #888888; }
#aviso.c0 { top: 16px; left: 16px; }
#aviso.c1 { top: 16px; right: 16px; }
#aviso.c2 { bottom: 16px; right: 16px; }
#aviso.c3 { bottom: 16px; left: 16px; }
#fim { display: none; position: fixed; left: 0; top: 0; width: 100%; height: 100%; align-items: center; justify-content: center; font: 32px sans-serif; color: #555555; background-color: #000000; }
</style>
</head>
<body>
<div id="aviso" class="c0"></div>
<div id="fim">Aquecimento encerrado</div>
<script>
(function () {
  var TOTAL = {{TOTAL}};
  var CORES = ['#ffffff', '#fff4e0', '#e8f4ff', '#d8ffd8', '#ffe0f0'];
  var aviso = document.getElementById('aviso');
  var fim = document.getElementById('fim');
  var body = document.body;

  var inicio = performance.now();
  var restante = TOTAL;
  var sincAt = inicio;
  var falhas = 0;
  var encerrado = false;
  var ctl = null, timeoutReq = null, timerSync = null, timerVisual = null;

  function restanteLocal() {
    return restante - (performance.now() - sincAt) / 1000;
  }

  function pintar() {
    var decorrido = (performance.now() - inicio) / 1000;
    var r = restanteLocal();
    if (r <= 0) { encerrar(); return; }
    body.style.backgroundColor = CORES[Math.floor(decorrido / 10) % CORES.length];
    aviso.className = 'c' + (Math.floor(decorrido / 30) % 4);
    var seg = Math.ceil(r);
    var mm = Math.floor(seg / 60), ss = seg % 60;
    aviso.textContent = 'Aquecendo a TV \u00b7 ' + (mm < 10 ? '0' : '') + mm + ':' + (ss < 10 ? '0' : '') + ss;
  }

  function limpar() {
    clearTimeout(timeoutReq);
    timeoutReq = null;
    ctl = null;
  }

  function agendar() {
    if (!encerrado) timerSync = setTimeout(sincronizar, 2000);
  }

  function sincronizar() {
    timerSync = null;
    if (encerrado) return;
    ctl = new AbortController();
    timeoutReq = setTimeout(function () { if (ctl) ctl.abort(); }, 4000);
    fetch('/status', { cache: 'no-store', signal: ctl.signal })
      .then(function (r) {
        if (!r.ok) throw new Error('status ' + r.status);
        return r.json();
      })
      .then(function (d) {
        limpar();
        if (encerrado) return;
        falhas = 0;
        if (!d || d.running !== true) { encerrar(); return; }
        restante = Number(d.remaining) || 0;
        sincAt = performance.now();
        agendar();
      }, function () {
        limpar();
        if (encerrado) return;
        falhas++;
        if (falhas >= 5) { encerrar(); return; }
        agendar();
      });
  }

  function encerrar() {
    if (encerrado) return;
    encerrado = true;
    clearInterval(timerVisual);
    clearTimeout(timerSync);
    clearTimeout(timeoutReq);
    if (ctl) ctl.abort();
    ctl = null;
    body.style.transition = 'none';
    body.style.backgroundColor = '#000000';
    aviso.style.display = 'none';
    fim.style.display = 'flex';
  }

  pintar();
  timerVisual = setInterval(pintar, 250);
  sincronizar();
})();
</script>
</body>
</html>
""";

    /// <summary>HTML da página para o tempo total informado (em segundos).</summary>
    public static string Html(int totalSeconds) =>
        Template.Replace("{{TOTAL}}", Math.Max(0, totalSeconds).ToString(CultureInfo.InvariantCulture));
}

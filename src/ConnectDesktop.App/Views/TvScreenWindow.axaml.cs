// Dono: g05.
using System.IO;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using ConnectDesktop.App.Services;
using ConnectDesktop.Core.Tv;

namespace ConnectDesktop.App.Views;

/// <summary>
/// Janela com a imagem da TV. Um laço de fundo pede quadros (JPEG 960x540) com uma captura adiantada,
/// decodifica fora da UI e troca a imagem na UI thread. Fechar a janela cancela o laço.
/// </summary>
public partial class TvScreenWindow : Window
{
    /// <summary>Quantidade de quadros usada na média de quadros/s.</summary>
    private const int FpsWindow = 10;

    private static readonly TimeSpan PausedCheckDelay = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan NoImageDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan DisconnectedDelay = TimeSpan.FromSeconds(1);

    private readonly TvController _tv;
    private readonly CancellationTokenSource _cts = new();
    private readonly Queue<DateTime> _frameTimes = new();
    private Bitmap? _current;
    private double _fps;
    private volatile bool _paused;
    private bool _closed;

    /// <summary>Construtor usado pelo carregador de XAML. A TV vem de <see cref="App.Controller"/>.</summary>
    public TvScreenWindow() : this(App.Controller?.Tv ?? throw new InvalidOperationException("O controlador do aplicativo não foi criado."))
    {
    }

    public TvScreenWindow(TvController tv)
    {
        _tv = tv;
        InitializeComponent();

        PauseButton.Click += OnPauseClick;
        Closed += OnClosed;
        Loc.Instance.LanguageChanged += RefreshTexts;
        RefreshTexts();

        _ = Task.Run(() => RunAsync(_cts.Token));
    }

    // ---------------- Laço de captura (fundo) ----------------

    /// <summary>Repete ciclos de captura até a janela fechar. Erros são registrados e não derrubam o laço.</summary>
    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await CaptureCycleAsync(ct);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    Log.Error("Falha ao atualizar a tela da TV.", ex);
                    await Task.Delay(DisconnectedDelay, ct);
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>
    /// Um ciclo: enquanto estiver conectado e sem pausa, mantém uma captura adiantada. Ao sair, nenhuma captura fica pendente.
    /// </summary>
    private async Task CaptureCycleAsync(CancellationToken ct)
    {
        if (_paused)
        {
            await Task.Delay(PausedCheckDelay, ct);
            return;
        }

        var client = _tv.Client;
        if (client is null || _tv.State != TvConnectionState.Connected)
        {
            ShowMessage("tv.screen.disconnected");
            await Task.Delay(DisconnectedDelay, ct);
            return;
        }

        var next = Observe(client.CaptureScreenAsync(ct));
        while (true)
        {
            var bytes = await next;
            ct.ThrowIfCancellationRequested();
            if (_paused || _tv.State != TvConnectionState.Connected)
                return;

            next = Observe(client.CaptureScreenAsync(ct));
            if (bytes is null)
            {
                ShowMessage("tv.screen.noImage");
                await Task.Delay(NoImageDelay, ct);
                continue;
            }

            var bitmap = await Task.Run(() =>
            {
                using var stream = new MemoryStream(bytes);
                return new Bitmap(stream);
            });
            Dispatcher.UIThread.Post(() => ShowFrame(bitmap));
        }
    }

    /// <summary>Marca a exceção como observada, para uma captura abandonada não virar exceção não observada.</summary>
    private static Task<byte[]?> Observe(Task<byte[]?> task)
    {
        _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously);
        return task;
    }

    private void ShowMessage(string key)
    {
        Dispatcher.UIThread.Post(() =>
        {
            if (_closed)
                return;
            MessageText.Text = Loc.Instance[key];
            MessageText.IsVisible = true;
        });
    }

    // ---------------- UI thread ----------------

    /// <summary>Mostra um quadro novo e descarta o anterior. Chamado só na UI thread.</summary>
    private void ShowFrame(Bitmap bitmap)
    {
        if (_closed)
        {
            bitmap.Dispose();
            return;
        }

        var old = _current;
        _current = bitmap;
        ScreenImage.Source = bitmap;
        old?.Dispose();

        MessageText.IsVisible = false;
        RecordFrame(DateTime.UtcNow);
    }

    /// <summary>Média de quadros/s dos últimos <see cref="FpsWindow"/> quadros.</summary>
    private void RecordFrame(DateTime now)
    {
        _frameTimes.Enqueue(now);
        while (_frameTimes.Count > FpsWindow)
            _frameTimes.Dequeue();

        var span = (_frameTimes.Last() - _frameTimes.First()).TotalSeconds;
        _fps = _frameTimes.Count < 2 || span <= 0 ? 0 : (_frameTimes.Count - 1) / span;
        FpsText.Text = Loc.Instance.Format("tv.screen.fps", _fps);
    }

    private void OnPauseClick(object? sender, RoutedEventArgs e)
    {
        _paused = !_paused;
        if (_paused)
        {
            _frameTimes.Clear();
            _fps = 0;
        }
        RefreshTexts();
    }

    /// <summary>Textos montados em código (botão de pausa e quadros/s): reaplica ao trocar o idioma e ao pausar.</summary>
    private void RefreshTexts()
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(RefreshTexts);
            return;
        }

        if (_closed)
            return;
        PauseButton.Content = Loc.Instance[_paused ? "tv.screen.resume" : "tv.screen.pause"];
        FpsText.Text = Loc.Instance.Format("tv.screen.fps", _fps);
    }

    private void OnClosed(object? sender, EventArgs e)
    {
        _closed = true;
        Loc.Instance.LanguageChanged -= RefreshTexts;
        _cts.Cancel();

        ScreenImage.Source = null;
        _current?.Dispose();
        _current = null;
        _frameTimes.Clear();
    }
}

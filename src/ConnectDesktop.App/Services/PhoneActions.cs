using ConnectDesktop.Core.Phone;
using ConnectDesktop.Core.Platform;
using ConnectDesktop.Core.Tv;

namespace ConnectDesktop.App.Services;

/// <summary>
/// Ações que o servidor do celular executa no PC (mouse, teclado, texto) e na TV LG (cliente conectado).
/// Usa o injetor da plataforma e o <see cref="TvController"/>. Nunca lança: erros vão para o Log.
/// </summary>
public sealed class PhoneActions : IPhoneActions
{
    private readonly IPlatform _platform;
    private readonly TvController _tv;
    private readonly IInputInjector? _injector;
    private readonly object _gate = new();
    private ScreenBounds _bounds = new(0, 0, 1, 1);
    private bool _lastTvConnected;

    public PhoneActions(IPlatform platform, TvController tv)
    {
        _platform = platform;
        _tv = tv;

        try
        {
            _injector = platform.CreateInjector();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao preparar o mouse e o teclado para o celular.", ex);
        }

        _bounds = ReadBounds();
        _lastTvConnected = IsTvConnected;
        _tv.Changed += OnTvChanged;
    }

    /// <summary>Área de trabalho atual (relida a cada uso; mantém a última boa se a leitura falhar).</summary>
    public ScreenBounds DesktopBounds
    {
        get
        {
            var bounds = ReadBounds();
            lock (_gate)
            {
                _bounds = bounds;
                return _bounds;
            }
        }
    }

    public void MouseMoveRelative(int dx, int dy)
    {
        try
        {
            if (_injector is null)
                return;

            var bounds = DesktopBounds;
            var (x, y) = _platform.Screen.GetCursorPosition();
            var targetX = Math.Clamp(x + dx, bounds.X, bounds.Right);
            var targetY = Math.Clamp(y + dy, bounds.Y, bounds.Bottom);
            _injector.MoveMouseAbsolute(targetX, targetY);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao mover o mouse pelo celular.", ex);
        }
    }

    public void MouseMoveNormalized(double x, double y)
    {
        try
        {
            if (_injector is null || double.IsNaN(x) || double.IsNaN(y))
                return;

            var bounds = DesktopBounds;
            var px = bounds.X + (int)Math.Round(Math.Clamp(x, 0, 1) * Math.Max(0, bounds.Width - 1));
            var py = bounds.Y + (int)Math.Round(Math.Clamp(y, 0, 1) * Math.Max(0, bounds.Height - 1));
            _injector.MoveMouseAbsolute(px, py);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao posicionar o mouse pelo celular.", ex);
        }
    }

    public void MouseButton(MouseButton button, bool down)
    {
        try
        {
            _injector?.MouseButton(button, down);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao apertar botão do mouse pelo celular.", ex);
        }
    }

    public void MouseWheel(int dx, int dy)
    {
        try
        {
            _injector?.MouseWheel(dx, dy);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao rolar o mouse pelo celular.", ex);
        }
    }

    public void Key(ushort hid, bool down)
    {
        try
        {
            _injector?.Key(hid, down);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao apertar tecla pelo celular.", ex);
        }
    }

    public void TypeText(string text)
    {
        try
        {
            UnicodeTyper.Type(text ?? string.Empty);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao digitar texto pelo celular.", ex);
        }
    }

    /// <summary>Cliente da TV se estiver conectada; senão null.</summary>
    public ILgTvClient? Tv
    {
        get
        {
            try
            {
                return IsTvConnected ? _tv.Client : null;
            }
            catch (Exception ex)
            {
                Log.Error("Falha ao ler o cliente da TV.", ex);
                return null;
            }
        }
    }

    /// <summary>Nome da TV conectada; null se não houver.</summary>
    public string? TvName
    {
        get
        {
            try
            {
                return IsTvConnected ? _tv.CurrentTv?.Name : null;
            }
            catch (Exception ex)
            {
                Log.Error("Falha ao ler o nome da TV.", ex);
                return null;
            }
        }
    }

    /// <summary>Dispara quando a TV conecta ou desconecta (não em cada mudança de estado intermediário).</summary>
    public event Action? TvChanged;

    private bool IsTvConnected => _tv.State == TvConnectionState.Connected;

    private void OnTvChanged()
    {
        bool changed;
        lock (_gate)
        {
            var connected = IsTvConnected;
            changed = connected != _lastTvConnected;
            _lastTvConnected = connected;
        }

        if (changed)
            TvChanged?.Invoke();
    }

    private ScreenBounds ReadBounds()
    {
        try
        {
            return _platform.Screen.GetDesktopBounds();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao ler a área de trabalho para o celular.", ex);
            lock (_gate)
            {
                return _bounds;
            }
        }
    }
}

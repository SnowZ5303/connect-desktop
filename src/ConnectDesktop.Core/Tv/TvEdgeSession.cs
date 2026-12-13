using System.Diagnostics;
using ConnectDesktop.Core.Layout;
using ConnectDesktop.Core.Platform;

namespace ConnectDesktop.Core.Tv;

/// <summary>
/// Mouse e teclado do PC na TV LG pela borda da tela (ver <see cref="ITvEdgeSession"/>).
/// Segue o mesmo padrão de <c>PrimarySession</c>: lock, <c>IsMovingToward</c>, botões segurados impedem entrar,
/// Ctrl+Alt+Esc sai e <c>SuppressLocalInput</c> liga/desliga conforme entra ou sai da TV.
/// Os eventos de captura chegam na thread do hook: nada aqui bloqueia (os comandos do <see cref="ILgTvClient"/> são síncronos e rápidos).
/// </summary>
public sealed class TvEdgeSession : ITvEdgeSession
{
    /// <summary>Tamanho do cursor virtual da TV (1920x1080).</summary>
    private const int VirtualMaxX = 1919;
    private const int VirtualMaxY = 1079;

    /// <summary>Um "clique" de roda (WHEEL_DELTA).</summary>
    private const int WheelStep = 120;

    private enum ExitReason { Edge, Shortcut, Closed }

    private readonly IInputCapture _capture;
    private readonly IScreenInfo _screen;
    private readonly ILgTvClient _tv;
    private readonly object _lock = new();
    private readonly HashSet<MouseButton> _heldButtons = new();

    private ScreenSide _side;
    /// <summary>Borda do PC pela qual a sessão entrou na TV (válida só enquanto <see cref="_onTv"/>).</summary>
    private ScreenSide _entrySide;
    private bool _onTv;
    private int _vx;
    private int _vy;
    private int _wheelAcc;
    private bool _leftCtrl, _rightCtrl, _leftAlt, _rightAlt, _leftShift, _rightShift;
    private bool _started;
    private bool _disposed;

    public TvEdgeSession(IInputCapture capture, IScreenInfo screen, ILgTvClient tv, ScreenSide side)
    {
        _capture = capture;
        _screen = screen;
        _tv = tv;
        _side = side;
    }

    public ScreenSide Side
    {
        get { lock (_lock) return _side; }
        set { lock (_lock) _side = value; }
    }

    /// <summary>Consultada antes de entrar. Padrão: sempre true.</summary>
    public Func<bool>? CanEnter { get; set; } = () => true;

    public bool IsOnTv
    {
        get { lock (_lock) return _onTv; }
    }

    public event Action<bool>? OnTvChanged;

    public void Start()
    {
        lock (_lock)
        {
            if (_started || _disposed) return;
            _started = true;
        }

        _capture.MouseMoved += OnMouseMoved;
        _capture.MouseButtonChanged += OnMouseButtonChanged;
        _capture.MouseWheel += OnMouseWheel;
        _capture.KeyChanged += OnKeyChanged;
        _capture.Start();
    }

    public void Dispose()
    {
        lock (_lock)
        {
            if (_disposed) return;
            _disposed = true;
        }

        _capture.MouseMoved -= OnMouseMoved;
        _capture.MouseButtonChanged -= OnMouseButtonChanged;
        _capture.MouseWheel -= OnMouseWheel;
        _capture.KeyChanged -= OnKeyChanged;

        ExitTv(ExitReason.Closed);

        try
        {
            _capture.SuppressLocalInput = false;
            _capture.Stop();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[TvEdgeSession] erro ao parar a captura: {ex.Message}");
        }
    }

    private void OnMouseMoved(MouseMoveEvent e)
    {
        bool onTv;
        lock (_lock)
        {
            if (_disposed) return;
            onTv = _onTv;
        }

        if (onTv)
            MoveOnTv(e.DX, e.DY);
        else
            TryEnter(e);
    }

    /// <summary>Fora da TV: entra se o mouse encostou na borda do lado da TV, indo para ela, sem botão segurado.</summary>
    private void TryEnter(MouseMoveEvent e)
    {
        ScreenSide side;
        lock (_lock)
        {
            if (_disposed || _onTv) return;
            if (_heldButtons.Count > 0) return;
            side = _side;
        }

        var bounds = _screen.GetDesktopBounds();
        if (!ScreenLayout.IsAtEdge(bounds, side, e.X, e.Y) || !IsMovingToward(side, e.DX, e.DY))
            return;

        if (!(CanEnter?.Invoke() ?? true))
            return;

        var position = ScreenLayout.PositionAlongEdge(bounds, side, e.X, e.Y);
        lock (_lock)
        {
            if (_disposed || _onTv) return;
            if (_heldButtons.Count > 0) return;

            _onTv = true;
            _entrySide = side;
            _wheelAcc = 0;
            PlaceVirtualCursor(side, position);
            _capture.SuppressLocalInput = true;
        }

        OnTvChanged?.Invoke(true);
    }

    /// <summary>
    /// Põe o cursor virtual colado na borda da TV oposta à borda de entrada do PC
    /// (ex.: entrada pelo topo do PC = cursor começa na parte de baixo da TV), na posição ao longo da borda.
    /// </summary>
    private void PlaceVirtualCursor(ScreenSide entrySide, double position)
    {
        var tvEdge = ScreenLayout.Opposite(entrySide);
        if (tvEdge is ScreenSide.Top or ScreenSide.Bottom)
        {
            _vx = (int)Math.Round(position * VirtualMaxX);
            _vy = tvEdge == ScreenSide.Bottom ? VirtualMaxY : 0;
        }
        else
        {
            _vy = (int)Math.Round(position * VirtualMaxY);
            _vx = tvEdge == ScreenSide.Right ? VirtualMaxX : 0;
        }
    }

    /// <summary>Na TV: manda o movimento ao ponteiro da TV e atualiza o cursor virtual; se passar da borda de saída, sai.</summary>
    private void MoveOnTv(int dx, int dy)
    {
        ScreenSide entrySide;
        lock (_lock)
        {
            if (!_onTv) return;
            entrySide = _entrySide;
        }

        _tv.PointerMove(dx, dy);

        // Borda de saída = a borda da TV encostada no PC (oposta à borda de entrada).
        var exitEdge = ScreenLayout.Opposite(entrySide);
        bool exit;
        double position;
        lock (_lock)
        {
            if (!_onTv) return;

            int nx = _vx + dx;
            int ny = _vy + dy;
            exit = exitEdge switch
            {
                ScreenSide.Right => nx > VirtualMaxX,
                ScreenSide.Left => nx < 0,
                ScreenSide.Top => ny < 0,
                ScreenSide.Bottom => ny > VirtualMaxY,
                _ => false
            };

            _vx = Math.Clamp(nx, 0, VirtualMaxX);
            _vy = Math.Clamp(ny, 0, VirtualMaxY);

            // Posição ao longo da borda de entrada do PC (0..1), usando o eixo perpendicular à borda.
            position = entrySide is ScreenSide.Top or ScreenSide.Bottom
                ? (double)_vx / VirtualMaxX
                : (double)_vy / VirtualMaxY;
        }

        if (exit)
            ExitTv(ExitReason.Edge, position);
    }

    private void OnMouseButtonChanged(MouseButtonEvent e)
    {
        bool onTv;
        lock (_lock)
        {
            if (e.Down) _heldButtons.Add(e.Button);
            else _heldButtons.Remove(e.Button);
            onTv = _onTv;
        }

        if (!onTv || !e.Down) return;

        switch (e.Button)
        {
            case MouseButton.Left:
                _tv.PointerClick();
                break;
            case MouseButton.Right:
                _tv.Button(TvButton.Back);
                break;
            case MouseButton.Middle:
                _tv.Button(TvButton.Home);
                break;
        }
    }

    private void OnMouseWheel(MouseWheelEvent e)
    {
        int steps;
        lock (_lock)
        {
            if (!_onTv) return;
            _wheelAcc += e.DY;
            steps = _wheelAcc / WheelStep;
            _wheelAcc %= WheelStep;
        }

        if (steps != 0)
            _tv.PointerScroll(0, steps);
    }

    private void OnKeyChanged(KeyEvent e)
    {
        bool emergency = false;
        bool shift = false;
        lock (_lock)
        {
            TrackModifier(e);
            if (!_onTv || !e.Down) return;

            if (e.Hid == HidKeys.Escape && (_leftCtrl || _rightCtrl) && (_leftAlt || _rightAlt))
                emergency = true;
            else
                shift = _leftShift || _rightShift;
        }

        if (emergency)
        {
            ExitTv(ExitReason.Shortcut);
            return;
        }

        var action = TvKeyMap.Map(e.Hid, shift);
        if (action is not { } a) return;

        if (a.Button is { } button)
            _tv.Button(button);
        else if (a.Text is { } text)
            _ = _tv.InsertTextAsync(text);
        else if (a.Delete > 0)
            _ = _tv.DeleteCharactersAsync(a.Delete);
    }

    private void TrackModifier(KeyEvent e)
    {
        switch (e.Hid)
        {
            case HidKeys.LeftCtrl: _leftCtrl = e.Down; break;
            case HidKeys.RightCtrl: _rightCtrl = e.Down; break;
            case HidKeys.LeftAlt: _leftAlt = e.Down; break;
            case HidKeys.RightAlt: _rightAlt = e.Down; break;
            case HidKeys.LeftShift: _leftShift = e.Down; break;
            case HidKeys.RightShift: _rightShift = e.Down; break;
        }
    }

    /// <summary>
    /// Sai da TV (só age se estiver na TV). Não chamar com o lock tomado.
    /// <see cref="ExitReason.Edge"/>: cursor do PC na borda de entrada, na posição <paramref name="position"/>.
    /// <see cref="ExitReason.Shortcut"/>: cursor no centro da tela. <see cref="ExitReason.Closed"/>: cursor não muda.
    /// </summary>
    private void ExitTv(ExitReason reason, double position = 0.0)
    {
        ScreenSide side;
        lock (_lock)
        {
            if (!_onTv) return;
            _onTv = false;
            _wheelAcc = 0;
            side = _entrySide;
            try
            {
                _capture.SuppressLocalInput = false;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[TvEdgeSession] erro ao religar a entrada local: {ex.Message}");
            }
        }

        try
        {
            if (reason == ExitReason.Edge)
            {
                var bounds = _screen.GetDesktopBounds();
                var (x, y) = ScreenLayout.PointOnEdge(bounds, side, position, 2);
                _screen.SetCursorPosition(x, y);
            }
            else if (reason == ExitReason.Shortcut)
            {
                var bounds = _screen.GetDesktopBounds();
                _screen.SetCursorPosition(bounds.X + bounds.Width / 2, bounds.Y + bounds.Height / 2);
            }
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[TvEdgeSession] erro ao posicionar o cursor: {ex.Message}");
        }

        OnTvChanged?.Invoke(false);
    }

    private static bool IsMovingToward(ScreenSide side, int dx, int dy) => side switch
    {
        ScreenSide.Left => dx < 0,
        ScreenSide.Right => dx > 0,
        ScreenSide.Top => dy < 0,
        ScreenSide.Bottom => dy > 0,
        _ => false
    };
}

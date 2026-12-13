using ConnectDesktop.Core.Layout;
using ConnectDesktop.Core.Platform;
using ConnectDesktop.Core.Tests.Fakes;
using ConnectDesktop.Core.Tv;
using Xunit;

namespace ConnectDesktop.Core.Tests;

/// <summary>
/// Sessão de borda com a TV: PC 1920x1080, TV na borda superior (Side = Top).
/// Entrar pelo topo do PC deixa o cursor virtual da TV colado na borda de baixo (y = 1079).
/// </summary>
public sealed class TvEdgeSessionTests
{
    private const ushort HidA = 0x04;
    private const ushort HidUp = 0x52;
    private const ushort HidEsc = HidKeys.Escape;

    /// <summary>Cliente da TV falso: só registra as chamadas.</summary>
    private sealed class FakeTv : ILgTvClient
    {
        public TvBrand Brand => TvBrand.LgWebOs;
        public TvCapabilities Capabilities => TvCapabilities.Pointer | TvCapabilities.Remote;
        public Task<bool> SubmitPairingCodeAsync(string code) => Task.FromResult(false);
        public readonly List<(int Dx, int Dy)> Moves = new();
        public readonly List<(int Dx, int Dy)> Scrolls = new();
        public readonly List<TvButton> Buttons = new();
        public readonly List<string> Texts = new();
        public readonly List<int> Deletes = new();
        public int Clicks;

        public TvConnectionState State => TvConnectionState.Connected;
        public TvInfo? Tv => null;
        public event Action<TvConnectionState>? StateChanged;

        public Task<string> ConnectAsync(TvInfo tv, string? clientKey, CancellationToken ct = default) => Task.FromResult("");
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task VolumeUpAsync() => Task.CompletedTask;
        public Task VolumeDownAsync() => Task.CompletedTask;
        public Task SetMuteAsync(bool mute) => Task.CompletedTask;
        public Task ChannelUpAsync() => Task.CompletedTask;
        public Task ChannelDownAsync() => Task.CompletedTask;
        public Task TurnOffAsync() => Task.CompletedTask;
        public Task OpenUrlAsync(string url) => Task.CompletedTask;
        public Task LaunchAppAsync(string appId) => Task.CompletedTask;
        public Task<IReadOnlyList<TvApp>> ListAppsAsync() => Task.FromResult<IReadOnlyList<TvApp>>(Array.Empty<TvApp>());
        public Task InsertTextAsync(string text)
        {
            Texts.Add(text);
            return Task.CompletedTask;
        }
        public Task SendEnterAsync() => Task.CompletedTask;
        public Task DeleteCharactersAsync(int count)
        {
            Deletes.Add(count);
            return Task.CompletedTask;
        }
        public Task ShowToastAsync(string message) => Task.CompletedTask;
        public Task<byte[]?> CaptureScreenAsync(CancellationToken ct = default) => Task.FromResult<byte[]?>(null);

        public void PointerMove(int dx, int dy) => Moves.Add((dx, dy));
        public void PointerClick() => Clicks++;
        public void PointerScroll(int dx, int dy) => Scrolls.Add((dx, dy));
        public void Button(TvButton button) => Buttons.Add(button);

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class Rig
    {
        public readonly FakeCapture Capture = new();
        public readonly FakeScreen Screen = new(new ScreenBounds(0, 0, 1920, 1080));
        public readonly FakeTv Tv = new();
        public readonly TvEdgeSession Session;

        public Rig()
        {
            Session = new TvEdgeSession(Capture, Screen, Tv, ScreenSide.Top);
            Session.Start();
        }

        /// <summary>Entra na TV: mouse encostado no topo (y = 0) subindo.</summary>
        public void EnterTv()
        {
            Capture.Move(500, 0, 0, -5);
        }
    }

    [Fact]
    public void Entra_na_TV_pela_borda_movendo_para_ela()
    {
        var rig = new Rig();

        rig.EnterTv();

        Assert.True(rig.Session.IsOnTv);
        Assert.True(rig.Capture.SuppressLocalInput);
    }

    [Fact]
    public void Nao_entra_quando_CanEnter_retorna_false()
    {
        var rig = new Rig();
        rig.Session.CanEnter = () => false;

        rig.EnterTv();

        Assert.False(rig.Session.IsOnTv);
        Assert.False(rig.Capture.SuppressLocalInput);
    }

    [Fact]
    public void Nao_entra_com_botao_segurado()
    {
        var rig = new Rig();
        rig.Capture.Button(MouseButton.Left, true);

        rig.EnterTv();

        Assert.False(rig.Session.IsOnTv);
    }

    [Fact]
    public void Nao_entra_sem_mover_para_a_borda()
    {
        var rig = new Rig();

        rig.Capture.Move(500, 0, 0, 5);

        Assert.False(rig.Session.IsOnTv);
    }

    [Fact]
    public void Movimento_na_TV_manda_PointerMove()
    {
        var rig = new Rig();
        rig.EnterTv();

        rig.Capture.Move(500, 0, 3, -4);

        Assert.Equal((3, -4), rig.Tv.Moves.Last());
    }

    [Fact]
    public void Voltar_pela_borda_sai_e_reposiciona_o_cursor()
    {
        var rig = new Rig();
        rig.EnterTv();
        rig.Capture.Move(500, 1079, 0, -100);
        bool stillOnTv = rig.Session.IsOnTv;

        rig.Capture.Move(500, 1079, 0, 200);

        Assert.True(stillOnTv);
        Assert.False(rig.Session.IsOnTv);
        Assert.False(rig.Capture.SuppressLocalInput);
        Assert.Equal((500, 2), rig.Screen.SetCursorCalls.Last());
    }

    [Fact]
    public void Ctrl_Alt_Esc_sai_da_TV_e_leva_o_cursor_ao_centro()
    {
        var rig = new Rig();
        rig.EnterTv();

        rig.Capture.Key(HidKeys.LeftCtrl, true);
        rig.Capture.Key(HidKeys.LeftAlt, true);
        rig.Capture.Key(HidEsc, true);

        Assert.False(rig.Session.IsOnTv);
        Assert.False(rig.Capture.SuppressLocalInput);
        Assert.Equal((960, 540), rig.Screen.SetCursorCalls.Last());
    }

    [Fact]
    public void Tecla_a_com_shift_manda_maiuscula()
    {
        var rig = new Rig();
        rig.EnterTv();

        rig.Capture.Key(HidKeys.LeftShift, true);
        rig.Capture.Key(HidA, true);

        Assert.Equal(new[] { "A" }, rig.Tv.Texts);
    }

    [Fact]
    public void Seta_manda_botao()
    {
        var rig = new Rig();
        rig.EnterTv();

        rig.Capture.Key(HidUp, true);

        Assert.Equal(new[] { TvButton.Up }, rig.Tv.Buttons);
    }

    [Fact]
    public void Botao_esquerdo_manda_clique_e_direito_manda_voltar()
    {
        var rig = new Rig();
        rig.EnterTv();

        rig.Capture.Button(MouseButton.Left, true);
        rig.Capture.Button(MouseButton.Left, false);
        rig.Capture.Button(MouseButton.Right, true);

        Assert.Equal(1, rig.Tv.Clicks);
        Assert.Equal(new[] { TvButton.Back }, rig.Tv.Buttons);
    }

    [Fact]
    public void Dispose_sai_da_TV_e_para_a_captura()
    {
        var rig = new Rig();
        rig.EnterTv();

        rig.Session.Dispose();

        Assert.False(rig.Session.IsOnTv);
        Assert.False(rig.Capture.SuppressLocalInput);
        Assert.True(rig.Capture.Stopped);
    }
}

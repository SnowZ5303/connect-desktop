using System.Globalization;
using ConnectDesktop.Core.Phone;
using ConnectDesktop.Core.Platform;
using ConnectDesktop.Core.Tv;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class PhoneCommandDispatcherTests
{
    [Fact]
    public void Move_manda_deslocamento_com_limite_de_2000()
    {
        var actions = new RecordingActions();
        var dispatcher = new PhoneCommandDispatcher(actions);

        dispatcher.Handle("""{"t":"move","dx":-3,"dy":5}""");
        dispatcher.Handle("""{"t":"move","dx":9999,"dy":-9999}""");

        Assert.Equal(new[] { "move -3,5", "move 2000,-2000" }, actions.Calls);
    }

    [Fact]
    public void Abs_limita_entre_zero_e_um()
    {
        var actions = new RecordingActions();
        var dispatcher = new PhoneCommandDispatcher(actions);

        dispatcher.Handle("""{"t":"abs","x":0.52,"y":0.31}""");
        dispatcher.Handle("""{"t":"abs","x":1.5,"y":-0.2}""");

        Assert.Equal(new[] { "abs 0.52,0.31", "abs 1,0" }, actions.Calls);
    }

    [Fact]
    public void Click_duplo_aperta_e_solta_duas_vezes()
    {
        var actions = new RecordingActions();
        var dispatcher = new PhoneCommandDispatcher(actions);

        dispatcher.Handle("""{"t":"click","b":"left","n":2}""");

        Assert.Equal(
            new[] { "btn Left True", "btn Left False", "btn Left True", "btn Left False" },
            actions.Calls);
    }

    [Fact]
    public void Btn_repassa_botao_e_estado()
    {
        var actions = new RecordingActions();
        var dispatcher = new PhoneCommandDispatcher(actions);

        dispatcher.Handle("""{"t":"btn","b":"right","down":true}""");

        Assert.Equal(new[] { "btn Right True" }, actions.Calls);
    }

    [Fact]
    public void Combo_aperta_em_ordem_e_solta_ao_contrario()
    {
        var actions = new RecordingActions();
        var dispatcher = new PhoneCommandDispatcher(actions);

        dispatcher.Handle("""{"t":"combo","hids":[227,43]}""");

        Assert.Equal(new[] { "key 227 True", "key 43 True", "key 43 False", "key 227 False" }, actions.Calls);
    }

    [Fact]
    public void Text_passa_o_texto_e_corta_em_500_caracteres()
    {
        var actions = new RecordingActions();
        var dispatcher = new PhoneCommandDispatcher(actions);

        dispatcher.Handle("""{"t":"text","s":"olá"}""");
        dispatcher.Handle("{\"t\":\"text\",\"s\":\"" + new string('a', 600) + "\"}");

        Assert.Equal("text olá", actions.Calls[0]);
        Assert.Equal("text " + new string('a', 500), actions.Calls[1]);
    }

    [Fact]
    public void Tvbtn_chama_o_botao_da_tv_sem_diferenciar_maiusculas()
    {
        var actions = new RecordingActions();
        var tv = new RecordingTv();
        actions.Tv = tv;
        var dispatcher = new PhoneCommandDispatcher(actions);

        dispatcher.Handle("""{"t":"tvbtn","name":"home"}""");

        Assert.Equal(new[] { "tv.button:Home" }, tv.Calls);
    }

    [Fact]
    public void Tvbtn_sem_tv_e_ignorado()
    {
        var actions = new RecordingActions();
        var dispatcher = new PhoneCommandDispatcher(actions);

        Assert.Null(Record.Exception(() => dispatcher.Handle("""{"t":"tvbtn","name":"Home"}""")));
        Assert.Empty(actions.Calls);
    }

    [Fact]
    public void Comandos_da_tv_chamam_o_cliente()
    {
        var actions = new RecordingActions();
        var tv = new RecordingTv();
        actions.Tv = tv;
        var dispatcher = new PhoneCommandDispatcher(actions);

        dispatcher.Handle("""{"t":"tvmove","dx":4,"dy":-2}""");
        dispatcher.Handle("""{"t":"tvclick"}""");
        dispatcher.Handle("""{"t":"tvscroll","dx":0,"dy":1}""");
        dispatcher.Handle("""{"t":"tvtext","s":"abc"}""");
        dispatcher.Handle("""{"t":"tventer"}""");
        dispatcher.Handle("""{"t":"tvdel","n":2}""");
        dispatcher.Handle("""{"t":"tvpower"}""");

        Assert.Equal(
            new[] { "tv.move:4,-2", "tv.click", "tv.scroll:0,1", "tv.text:abc", "tv.enter", "tv.del:2", "tv.off" },
            tv.Calls);
    }

    [Fact]
    public void Json_invalido_e_comando_desconhecido_nao_lancam()
    {
        var actions = new RecordingActions();
        var dispatcher = new PhoneCommandDispatcher(actions);

        Assert.Null(Record.Exception(() => dispatcher.Handle("{nao é json")));
        Assert.Null(Record.Exception(() => dispatcher.Handle("[]")));
        Assert.Null(Record.Exception(() => dispatcher.Handle("")));
        Assert.Null(Record.Exception(() => dispatcher.Handle("""{"t":"nope"}""")));
        Assert.Null(Record.Exception(() => dispatcher.Handle("""{"t":"move","dx":"x"}""")));
        Assert.Empty(actions.Calls);
    }

    /// <summary>Ações do PC gravadas em uma lista, para conferir a ordem e os valores.</summary>
    private sealed class RecordingActions : IPhoneActions
    {
        public List<string> Calls { get; } = new();
        public ScreenBounds DesktopBounds { get; } = new(0, 0, 1920, 1080);
        public ITvClient? Tv { get; set; }
        public string? TvName => Tv == null ? null : "TV teste";

        public event Action? TvChanged
        {
            add { }
            remove { }
        }

        public void MouseMoveRelative(int dx, int dy) => Calls.Add($"move {dx},{dy}");

        public void MouseMoveNormalized(double x, double y) =>
            Calls.Add($"abs {x.ToString(CultureInfo.InvariantCulture)},{y.ToString(CultureInfo.InvariantCulture)}");

        public void MouseButton(MouseButton button, bool down) => Calls.Add($"btn {button} {down}");

        public void MouseWheel(int dx, int dy) => Calls.Add($"wheel {dx},{dy}");

        public void Key(ushort hid, bool down) => Calls.Add($"key {hid} {down}");

        public void TypeText(string text) => Calls.Add("text " + text);
    }

    /// <summary>Cliente da TV gravando as chamadas (só o necessário para o teste).</summary>
    private sealed class RecordingTv : ITvClient
    {
        public TvBrand Brand => TvBrand.LgWebOs;
        public TvCapabilities Capabilities => (TvCapabilities)0x1FF;
        public Task<bool> SubmitPairingCodeAsync(string code) => Task.FromResult(false);
        public List<string> Calls { get; } = new();
        public TvConnectionState State => TvConnectionState.Connected;
        public TvInfo? Tv => new TvInfo("192.168.0.2", "Sala");

        public event Action<TvConnectionState>? StateChanged
        {
            add { }
            remove { }
        }

        public Task<string> ConnectAsync(TvInfo tv, string? clientKey, CancellationToken ct = default) => Task.FromResult("");
        public Task DisconnectAsync() => Task.CompletedTask;
        public Task VolumeUpAsync() => Task.CompletedTask;
        public Task VolumeDownAsync() => Task.CompletedTask;
        public Task SetMuteAsync(bool mute) => Task.CompletedTask;
        public Task ChannelUpAsync() => Task.CompletedTask;
        public Task ChannelDownAsync() => Task.CompletedTask;

        public Task TurnOffAsync()
        {
            Calls.Add("tv.off");
            return Task.CompletedTask;
        }

        public Task OpenUrlAsync(string url) => Task.CompletedTask;
        public Task LaunchAppAsync(string appId) => Task.CompletedTask;
        public Task<IReadOnlyList<TvApp>> ListAppsAsync() => Task.FromResult<IReadOnlyList<TvApp>>(Array.Empty<TvApp>());

        public Task InsertTextAsync(string text)
        {
            Calls.Add("tv.text:" + text);
            return Task.CompletedTask;
        }

        public Task SendEnterAsync()
        {
            Calls.Add("tv.enter");
            return Task.CompletedTask;
        }

        public Task DeleteCharactersAsync(int count)
        {
            Calls.Add($"tv.del:{count}");
            return Task.CompletedTask;
        }

        public Task ShowToastAsync(string message) => Task.CompletedTask;
        public Task<byte[]?> CaptureScreenAsync(CancellationToken ct = default) => Task.FromResult<byte[]?>(null);

        public void PointerMove(int dx, int dy) => Calls.Add($"tv.move:{dx},{dy}");
        public void PointerClick() => Calls.Add("tv.click");
        public void PointerScroll(int dx, int dy) => Calls.Add($"tv.scroll:{dx},{dy}");
        public void Button(TvButton button) => Calls.Add($"tv.button:{button}");

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}

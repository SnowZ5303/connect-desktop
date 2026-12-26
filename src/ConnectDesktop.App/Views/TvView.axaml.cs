// Dono: g05.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using ConnectDesktop.App.Services;
using ConnectDesktop.Core.Layout;
using ConnectDesktop.Core.Settings;
using ConnectDesktop.Core.Tv;
using ConnectDesktop.Core.Tv.WebOsApp;

namespace ConnectDesktop.App.Views;

/// <summary>
/// Tela "TV": conexão com TVs de várias marcas (LG webOS, Samsung, Android TV, Roku), controle remoto, touchpad,
/// digitação, links/apps e mouse e teclado do PC na TV pela borda da tela. Cada recurso aparece só se a TV tiver a capacidade.
/// </summary>
public partial class TvView : UserControl
{
    /// <summary>Quanto (px) o dedo precisa andar para virar arrasto; menos que isso é toque.</summary>
    private const double PadClickSlop = 4;

    /// <summary>Ganho do touchpad: pixels do painel → movimento do ponteiro da TV.</summary>
    private const double PadGain = 1.5;

    /// <summary>Minutos oferecidos no cartão "Aquecer a TV".</summary>
    private static readonly int[] WarmMinuteOptions = { 10, 20, 30 };

    private bool _loading;
    private bool _muted;
    private bool _padDown;
    private bool _padMoved;
    private bool _attached;
    private Point _padStart;
    private Point _padLast;
    private TvScreenWindow? _screenWindow;
    private int _warmMinutes = 10;
    private readonly DispatcherTimer _warmTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    private static TvController? Tv => App.Controller?.Tv;
    private static ITvClient? Client => Tv?.Client;

    public TvView()
    {
        InitializeComponent();

        ScanButton.Click += async (_, _) => await RunTvAsync(tv => tv.ScanAsync());
        ConnectIpButton.Click += async (_, _) => await ConnectToAddressAsync();
        AddressBox.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            await ConnectToAddressAsync();
        };
        CastButton.Click += async (_, _) => await RunTvAsync(tv => tv.IsCasting ? tv.StopCastAsync() : tv.StartCastAsync());
        WarmButton.Click += async (_, _) => await RunTvAsync(tv => tv.IsWarmingUp ? tv.StopWarmupAsync() : tv.StartWarmupAsync(_warmMinutes));
        ScreenButton.Click += (_, _) => OpenScreenWindow();
        DisconnectButton.Click += async (_, _) => await RunTvAsync(tv => tv.DisconnectAsync());
        ForgetButton.Click += async (_, _) => await ConfirmForgetAsync(Tv?.CurrentTv?.Host, Tv?.CurrentTv?.Name);

        PairConfirmButton.Click += async (_, _) => await SubmitPairingCodeAsync();
        PairCodeBox.TextChanged += (_, _) => FilterPairingCode();
        ToastSendButton.Click += async (_, _) => await SendToastAsync();

        VolumeUpButton.Click += async (_, _) => await RunClientAsync(c => c.VolumeUpAsync());
        VolumeDownButton.Click += async (_, _) => await RunClientAsync(c => c.VolumeDownAsync());
        MuteButton.Click += async (_, _) => await ToggleMuteAsync();
        ChannelUpButton.Click += async (_, _) => await RunClientAsync(c => c.ChannelUpAsync());
        ChannelDownButton.Click += async (_, _) => await RunClientAsync(c => c.ChannelDownAsync());
        TurnOffButton.Click += async (_, _) => await RunClientAsync(c => c.TurnOffAsync());

        TouchPad.PointerPressed += OnPadPressed;
        TouchPad.PointerMoved += OnPadMoved;
        TouchPad.PointerReleased += OnPadReleased;
        TouchPad.PointerCaptureLost += (_, _) => _padDown = false;
        TouchPad.PointerWheelChanged += OnPadWheel;
        TouchClickButton.Click += (_, _) => Try(() => Client?.PointerClick());
        TouchBackButton.Click += (_, _) => Try(() => Client?.Button(TvButton.Back));

        TypeEnterButton.Click += async (_, _) => await RunClientAsync(c => c.SendEnterAsync());
        TypeDeleteButton.Click += async (_, _) => await RunClientAsync(c => c.DeleteCharactersAsync(1));
        SendTextButton.Click += async (_, _) => await SendTextAsync();
        TypeBox.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            await SendTextAsync();
        };

        ClipboardOpenButton.Click += async (_, _) => await OpenClipboardLinkAsync();
        OpenUrlButton.Click += async (_, _) => await OpenTypedUrlAsync();
        YouTubeButton.Click += async (_, _) => await RunClientAsync(c => c.LaunchAppAsync("youtube.leanback.v4"));
        NetflixButton.Click += async (_, _) => await RunClientAsync(c => c.LaunchAppAsync("netflix"));
        BrowserButton.Click += async (_, _) => await RunClientAsync(c => c.LaunchAppAsync("com.webos.app.browser"));
        LoadAppsButton.Click += async (_, _) => await LoadAppsAsync();

        EdgeCheck.IsCheckedChanged += (_, _) => OnEdgeChanged();
        SideCombo.SelectionChanged += (_, _) => OnEdgeChanged();

        BuildSideItems();

        BuildCastQualityItems();
        CastQualityCombo.SelectionChanged += (_, _) => OnCastQualityChanged();

        BuildWarmMinutesItems();
        WarmMinutesCombo.SelectionChanged += (_, _) => OnWarmMinutesChanged();
        _warmTimer.Tick += (_, _) => OnWarmTick();

        WarmAppToggle.Click += (_, _) => WarmAppPanel.IsVisible = !WarmAppPanel.IsVisible;
        WarmAppCodeBox.TextChanged += (_, _) => RefreshWarmApp(Tv);
        WarmAppCodeBox.KeyDown += async (_, e) =>
        {
            if (e.Key != Key.Enter)
                return;
            e.Handled = true;
            if (WarmAppInstallButton.IsEnabled)
                await InstallWarmAppAsync();
        };
        WarmAppInstallButton.Click += async (_, _) => await InstallWarmAppAsync();

        AttachedToVisualTree += (_, _) => Subscribe();
        DetachedFromVisualTree += (_, _) => Unsubscribe();
    }

    // ---------------- Assinaturas e atualização da tela ----------------

    private void Subscribe()
    {
        var tv = Tv;
        if (tv is not null)
            tv.Changed += Refresh;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        _attached = true;
        OnLanguageChanged();
    }

    private void Unsubscribe()
    {
        var tv = Tv;
        if (tv is not null)
            tv.Changed -= Refresh;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
        _attached = false;
        _warmTimer.Stop();
    }

    private void OnLanguageChanged()
    {
        BuildSideItems();
        BuildWarmMinutesItems();
        Refresh();
    }

    /// <summary>Atualiza todos os cartões a partir do estado do TvController.</summary>
    private void Refresh()
    {
        var tv = Tv;
        var state = tv?.State ?? TvConnectionState.Disconnected;
        var current = tv?.CurrentTv;
        var connected = state == TvConnectionState.Connected;
        var caps = tv?.Capabilities ?? TvCapabilities.None;

        CurrentTvText.Text = current is null
            ? Loc.Instance["tv.current.none"]
            : Loc.Instance.Format("tv.current.info", current.Name, current.Host);
        StateLabel.Text = StateText(state);
        var hint = BrandHint(tv?.Client?.Brand);
        HintText.Text = hint ?? string.Empty;
        HintText.IsVisible = hint is not null;
        ScreenButton.IsVisible = caps.HasFlag(TvCapabilities.ScreenCapture);
        ScreenButton.IsEnabled = connected;
        DisconnectButton.IsEnabled = state != TvConnectionState.Disconnected;
        ForgetButton.IsEnabled = current is not null;

        var error = tv?.ErrorText;
        ErrorLabel.Text = error ?? string.Empty;
        ErrorLabel.IsVisible = !string.IsNullOrEmpty(error);

        RefreshPairing(tv, state);
        RebuildSaved(tv);

        var scanning = tv?.IsScanning ?? false;
        ScanButton.IsEnabled = !scanning;
        ScanProgress.IsVisible = scanning;
        RebuildFound(tv?.FoundTvs ?? Array.Empty<TvInfo>());

        RemotePanel.IsEnabled = connected;
        RemoteNotice.IsVisible = !connected;
        MuteButton.Content = Loc.Instance[_muted ? "tv.remote.unmute" : "tv.remote.mute"];
        TurnOffButton.IsVisible = caps.HasFlag(TvCapabilities.Power);

        TouchCard.IsVisible = caps.HasFlag(TvCapabilities.Pointer);
        EdgeCard.IsVisible = caps.HasFlag(TvCapabilities.Pointer);
        TypeCard.IsVisible = caps.HasFlag(TvCapabilities.Text);
        ToastCard.IsVisible = caps.HasFlag(TvCapabilities.Toast);
        LinksCard.IsVisible = caps.HasFlag(TvCapabilities.OpenUrl) || caps.HasFlag(TvCapabilities.Apps);
        OpenUrlPanel.IsVisible = caps.HasFlag(TvCapabilities.OpenUrl);
        AppsPanel.IsVisible = caps.HasFlag(TvCapabilities.Apps);
        CastCard.IsVisible = caps.HasFlag(TvCapabilities.CastScreen) && caps.HasFlag(TvCapabilities.OpenUrl);

        _loading = true;
        try
        {
            EdgeCheck.IsChecked = tv?.EdgeEnabled ?? false;
            SelectSide(tv?.EdgeSide ?? ScreenSide.Right);
            SelectCastPreset(tv?.CastPreset.Id ?? "1080p60");
        }
        finally
        {
            _loading = false;
        }
        OnTvText.IsVisible = tv?.IsOnTv ?? false;
        RefreshCast(tv);
        RefreshWarm(tv, state, caps);
        RefreshWarmApp(tv);
    }

    /// <summary>Cartão de pareamento: aceitar o aviso na TV, ou digitar o código da Android TV.</summary>
    private void RefreshPairing(TvController? tv, TvConnectionState state)
    {
        var needsCode = tv?.NeedsPairingCode ?? false;
        var waiting = state == TvConnectionState.WaitingForPairing;
        PairCard.IsVisible = needsCode || waiting;
        PairWaitText.IsVisible = waiting;
        PairCodePanel.IsVisible = needsCode;
    }

    /// <summary>Atualiza o cartão de transmissão: botão Iniciar/Parar, estatísticas e aviso sem FFmpeg.</summary>
    private void RefreshCast(TvController? tv)
    {
        var casting = tv?.IsCasting ?? false;
        var connected = (tv?.State ?? TvConnectionState.Disconnected) == TvConnectionState.Connected;
        var ffmpeg = tv?.FfmpegAvailable ?? false;

        CastNoFfmpegText.IsVisible = !ffmpeg;
        CastButton.Content = Loc.Instance[casting ? "tv.cast.stop" : "tv.cast.start"];
        CastButton.IsEnabled = ffmpeg && (connected || casting);

        CastStatsText.IsVisible = casting;
        if (casting)
        {
            var stats = tv?.LastCastStats;
            CastStatsText.Text = stats is null
                ? Loc.Instance["tv.cast.waiting"]
                : Loc.Instance.Format("tv.cast.stats", stats.Fps, stats.BufferMs, tv?.CastEncoder ?? string.Empty);
        }
    }

    /// <summary>Atualiza o cartão "Aquecer a TV": botão Iniciar/Parar, seletor de tempo e o aviso de tempo restante.</summary>
    private void RefreshWarm(TvController? tv, TvConnectionState state, TvCapabilities caps)
    {
        var warming = tv?.IsWarmingUp ?? false;
        var connected = state == TvConnectionState.Connected;

        WarmCard.IsVisible = caps.HasFlag(TvCapabilities.OpenUrl);
        WarmButton.Content = Loc.Instance[warming ? "tv.warm.stop" : "tv.warm.start"];
        WarmButton.IsEnabled = connected || warming;
        WarmMinutesCombo.IsEnabled = !warming;
        WarmStatusText.IsVisible = warming;
        if (warming)
            UpdateWarmRemaining();

        UpdateWarmTimer(warming);
    }

    /// <summary>Mostra o tempo restante ("mm:ss") no texto de status; não mexe no resto da página.</summary>
    private void UpdateWarmRemaining()
    {
        var remaining = Tv?.WarmupRemaining ?? TimeSpan.Zero;
        var text = $"{(int)remaining.TotalMinutes:00}:{remaining.Seconds:00}";
        WarmStatusText.Text = Loc.Instance.Format("tv.warm.remaining", text);
    }

    /// <summary>O timer de 1 s só roda enquanto aquece e a view está anexada à árvore visual.</summary>
    private void UpdateWarmTimer(bool warming)
    {
        var run = _attached && warming;
        if (run && !_warmTimer.IsEnabled)
            _warmTimer.Start();
        else if (!run && _warmTimer.IsEnabled)
            _warmTimer.Stop();
    }

    private void OnWarmTick()
    {
        var tv = Tv;
        if (tv is null || !tv.IsWarmingUp)
        {
            _warmTimer.Stop();
            return;
        }
        UpdateWarmRemaining();
    }

    /// <summary>Cria os itens de tempo (10, 20 e 30 min) sem disparar a mudança, mantendo o escolhido.</summary>
    private void BuildWarmMinutesItems()
    {
        var wasLoading = _loading;
        _loading = true;
        try
        {
            WarmMinutesCombo.Items.Clear();
            foreach (var minutes in WarmMinuteOptions)
            {
                var item = new ComboBoxItem { Content = Loc.Instance.Format("tv.warm.minutes", minutes), Tag = minutes };
                WarmMinutesCombo.Items.Add(item);
                if (minutes == _warmMinutes)
                    WarmMinutesCombo.SelectedItem = item;
            }
        }
        finally
        {
            _loading = wasLoading;
        }
    }

    private void OnWarmMinutesChanged()
    {
        if (_loading)
            return;

        if (WarmMinutesCombo.SelectedItem is ComboBoxItem { Tag: int minutes })
            _warmMinutes = minutes;
    }

    // ---------------- App na própria TV (instalar pelo Modo Desenvolvedor) ----------------

    /// <summary>
    /// Atualiza o painel "App na própria TV": aparece só para TV LG, o botão só com código e fora de uma instalação,
    /// e mostra a etapa atual ou o resultado. Não mexe no texto que o usuário digitou.
    /// </summary>
    private void RefreshWarmApp(TvController? tv)
    {
        var isLg = tv?.CurrentTv?.Brand == TvBrand.LgWebOs;
        WarmAppToggle.IsVisible = isLg;
        if (!isLg)
            WarmAppPanel.IsVisible = false;

        var installing = tv?.IsInstallingApp ?? false;
        WarmAppCodeBox.IsEnabled = !installing;
        WarmAppInstallButton.IsEnabled = !installing && !string.IsNullOrWhiteSpace(WarmAppCodeBox.Text);

        var text = installing
            ? Loc.Instance[InstallStepKey(tv?.InstallStep ?? WebOsInstallStep.GettingKey)]
            : tv?.InstallMessage;
        WarmAppStatusText.Text = text ?? string.Empty;
        WarmAppStatusText.IsVisible = !string.IsNullOrEmpty(text);

        if (tv?.InstallFailed == true)
            WarmAppStatusText.Foreground = this.FindResource("StatusErrorBrush") as IBrush;
        else
            WarmAppStatusText.ClearValue(TextBlock.ForegroundProperty);
    }

    /// <summary>Chave do texto de cada etapa da instalação.</summary>
    private static string InstallStepKey(WebOsInstallStep step) => step switch
    {
        WebOsInstallStep.GettingKey => "tv.app.st.key",
        WebOsInstallStep.Connecting => "tv.app.st.connect",
        WebOsInstallStep.Uploading => "tv.app.st.upload",
        WebOsInstallStep.Installing => "tv.app.st.install",
        _ => "tv.app.st.done"
    };

    /// <summary>Instala com a Passphrase digitada. A caixa só é limpa depois de dar certo.</summary>
    private async Task InstallWarmAppAsync()
    {
        var tv = Tv;
        if (tv is null)
            return;

        await RunTvAsync(t => t.InstallWarmupAppAsync(WarmAppCodeBox.Text ?? string.Empty));
        if (!tv.IsInstallingApp && !tv.InstallFailed && tv.InstallStep == WebOsInstallStep.Done)
            WarmAppCodeBox.Text = string.Empty;
        RefreshWarmApp(tv);
    }

    private static string StateText(TvConnectionState state) => state switch
    {
        TvConnectionState.Connecting => Loc.Instance["tv.state.connecting"],
        TvConnectionState.WaitingForPairing => Loc.Instance["tv.state.pairing"],
        TvConnectionState.WaitingForCode => Loc.Instance["tv.state.code"],
        TvConnectionState.Connected => Loc.Instance["tv.state.connected"],
        _ => Loc.Instance["tv.state.disconnected"]
    };

    /// <summary>Dica da marca (null se a marca não precisa de dica).</summary>
    private static string? BrandHint(TvBrand? brand) => brand switch
    {
        TvBrand.SamsungTizen => Loc.Instance["tv.hint.samsung"],
        TvBrand.AndroidTv => Loc.Instance["tv.hint.android"],
        TvBrand.Roku => Loc.Instance["tv.hint.roku"],
        _ => null
    };

    /// <summary>Nome legível da marca.</summary>
    private static string BrandName(TvBrand brand) => brand switch
    {
        TvBrand.SamsungTizen => Loc.Instance["tv.brand.samsung"],
        TvBrand.AndroidTv => Loc.Instance["tv.brand.android"],
        TvBrand.Roku => Loc.Instance["tv.brand.roku"],
        _ => Loc.Instance["tv.brand.lg"]
    };

    /// <summary>Lista as TVs achadas pela busca, com o botão Conectar em cada uma.</summary>
    private void RebuildFound(IReadOnlyList<TvInfo> found)
    {
        FoundList.Children.Clear();
        foreach (var info in found)
        {
            var name = new TextBlock { Text = info.Name, Classes = { "rowTitle" } };
            var host = new TextBlock { Text = $"{BrandName(info.Brand)} · {info.Host}", Classes = { "muted" } };
            var text = new StackPanel { Spacing = 4 };
            text.Children.Add(name);
            text.Children.Add(host);

            var connect = new Button
            {
                Content = Loc.Instance["tv.find.connect"],
                Classes = { "primary" },
                VerticalAlignment = VerticalAlignment.Center
            };
            connect.Click += async (_, _) => await RunTvAsync(tv => tv.ConnectAsync(info));

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            grid.Children.Add(text);
            Grid.SetColumn(connect, 1);
            grid.Children.Add(connect);

            FoundList.Children.Add(new Border { Classes = { "row" }, Child = grid });
        }
        FoundEmptyText.IsVisible = found.Count == 0;
    }

    /// <summary>Lista as TVs salvas, com Usar (troca de TV) e Esquecer em cada uma.</summary>
    private void RebuildSaved(TvController? tv)
    {
        SavedList.Children.Clear();
        var saved = tv?.SavedTvs ?? Array.Empty<SavedTv>();
        var active = tv?.ActiveTvHost ?? string.Empty;
        foreach (var item in saved)
        {
            var host = item.Host;
            var isActive = host == active;

            var title = new TextBlock
            {
                Text = string.IsNullOrEmpty(item.Name) ? host : item.Name,
                Classes = { "rowTitle" }
            };
            var info = new TextBlock
            {
                Text = isActive
                    ? $"{BrandName(item.Brand)} · {host} · {Loc.Instance["tv.saved.active"]}"
                    : $"{BrandName(item.Brand)} · {host}",
                Classes = { "muted" }
            };
            var text = new StackPanel { Spacing = 4 };
            text.Children.Add(title);
            text.Children.Add(info);

            var use = new Button
            {
                Content = Loc.Instance["tv.saved.use"],
                Classes = { "primary" },
                IsEnabled = !isActive,
                VerticalAlignment = VerticalAlignment.Center
            };
            use.Click += async (_, _) => await RunTvAsync(t => t.SwitchToAsync(host));

            var forget = new Button
            {
                Content = Loc.Instance["tv.saved.forget"],
                Classes = { "tile" },
                VerticalAlignment = VerticalAlignment.Center
            };
            forget.Click += async (_, _) => await ConfirmForgetAsync(host, item.Name);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, VerticalAlignment = VerticalAlignment.Center };
            buttons.Children.Add(use);
            buttons.Children.Add(forget);

            var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            grid.Children.Add(text);
            Grid.SetColumn(buttons, 1);
            grid.Children.Add(buttons);

            SavedList.Children.Add(new Border { Classes = { "row" }, Child = grid });
        }
        SavedEmptyText.IsVisible = saved.Count == 0;
    }

    // ---------------- Pareamento (código da Android TV) ----------------

    /// <summary>Mantém só hexadecimal (0-9, A-F), em maiúsculas, com no máximo 6 caracteres.</summary>
    private void FilterPairingCode()
    {
        var text = PairCodeBox.Text ?? string.Empty;
        var clean = new string(text.ToUpperInvariant().Where(c => Uri.IsHexDigit(c)).Take(6).ToArray());
        if (clean != text)
            PairCodeBox.Text = clean;
    }

    private async Task SubmitPairingCodeAsync()
    {
        var code = (PairCodeBox.Text ?? string.Empty).Trim().ToUpperInvariant();
        if (code.Length != 6)
            return;

        await RunTvAsync(tv => tv.SubmitPairingCodeAsync(code));
        if (Tv?.NeedsPairingCode != true)
            PairCodeBox.Text = string.Empty;
    }

    // ---------------- Aviso na TV ----------------

    private async Task SendToastAsync()
    {
        var text = (ToastBox.Text ?? string.Empty).Trim();
        if (text.Length == 0)
            return;

        await RunClientAsync(c => c.ShowToastAsync(text));
        ToastBox.Text = string.Empty;
    }

    // ---------------- Idioma do seletor de borda ----------------

    /// <summary>Recria os itens do seletor de lado (textos no idioma atual) sem disparar a mudança.</summary>
    private void BuildSideItems()
    {
        var wasLoading = _loading;
        _loading = true;
        try
        {
            SideCombo.Items.Clear();
            SideCombo.Items.Add(SideItem(ScreenSide.Left, "tv.share.sideLeft"));
            SideCombo.Items.Add(SideItem(ScreenSide.Right, "tv.share.sideRight"));
            SideCombo.Items.Add(SideItem(ScreenSide.Top, "tv.share.sideTop"));
            SideCombo.Items.Add(SideItem(ScreenSide.Bottom, "tv.share.sideBottom"));
        }
        finally
        {
            _loading = wasLoading;
        }
    }

    private static ComboBoxItem SideItem(ScreenSide side, string key)
        => new() { Content = Loc.Instance[key], Tag = side.ToString() };

    // ---------------- Qualidade da transmissão ----------------

    /// <summary>Cria os itens de qualidade (Tag = id de CastPreset) sem disparar a mudança.</summary>
    private void BuildCastQualityItems()
    {
        var wasLoading = _loading;
        _loading = true;
        try
        {
            CastQualityCombo.Items.Clear();
            CastQualityCombo.Items.Add(new ComboBoxItem { Content = "1080p · 60 qps", Tag = "1080p60" });
            CastQualityCombo.Items.Add(new ComboBoxItem { Content = "720p · 60 qps", Tag = "720p60" });
            CastQualityCombo.Items.Add(new ComboBoxItem { Content = "1080p · 30 qps", Tag = "1080p30" });
        }
        finally
        {
            _loading = wasLoading;
        }
    }

    private void SelectCastPreset(string id)
    {
        foreach (var item in CastQualityCombo.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag as string == id)
            {
                CastQualityCombo.SelectedItem = item;
                return;
            }
        }
    }

    private void OnCastQualityChanged()
    {
        if (_loading)
            return;

        var tv = Tv;
        if (tv is null || CastQualityCombo.SelectedItem is not ComboBoxItem { Tag: string id })
            return;
        tv.SetCastPreset(id);
    }

    private void SelectSide(ScreenSide side)
    {
        foreach (var item in SideCombo.Items.OfType<ComboBoxItem>())
        {
            if (item.Tag as string == side.ToString())
            {
                SideCombo.SelectedItem = item;
                return;
            }
        }
    }

    private ScreenSide? SelectedSide()
        => SideCombo.SelectedItem is ComboBoxItem { Tag: string tag } && Enum.TryParse<ScreenSide>(tag, out var side)
            ? side
            : null;

    // ---------------- Tela da TV ----------------

    /// <summary>Abre a janela da tela da TV (uma só); se ela já estiver aberta, traz para frente.</summary>
    private void OpenScreenWindow()
    {
        if (_screenWindow is not null)
        {
            _screenWindow.Activate();
            return;
        }

        var tv = Tv;
        if (tv is null)
            return;

        try
        {
            var window = new TvScreenWindow(tv);
            window.Closed += (_, _) =>
            {
                if (ReferenceEquals(_screenWindow, window))
                    _screenWindow = null;
            };
            _screenWindow = window;
            window.Show();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao abrir a tela da TV.", ex);
        }
    }

    // ---------------- Encontrar e conectar ----------------

    private async Task ConnectToAddressAsync()
    {
        var host = AddressBox.Text?.Trim() ?? string.Empty;
        if (host.Length == 0)
            return;
        await RunTvAsync(tv => tv.ConnectToAddressAsync(host));
    }

    // ---------------- Controle remoto ----------------

    /// <summary>Botões com Tag = nome de <see cref="TvButton"/> (ex.: "Up", "D5").</summary>
    private void OnKeyClick(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: string name } || !Enum.TryParse<TvButton>(name, out var key))
            return;
        Try(() => Client?.Button(key));
    }

    private async Task ToggleMuteAsync()
    {
        var target = !_muted;
        _muted = target;
        Refresh();
        await RunClientAsync(c => c.SetMuteAsync(target));
    }

    // ---------------- Touchpad ----------------

    private void OnPadPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(TouchPad).Properties.IsLeftButtonPressed)
            return;

        _padDown = true;
        _padMoved = false;
        _padStart = e.GetPosition(TouchPad);
        _padLast = _padStart;
        e.Pointer.Capture(TouchPad);
        e.Handled = true;
    }

    private void OnPadMoved(object? sender, PointerEventArgs e)
    {
        if (!_padDown)
            return;

        var point = e.GetPosition(TouchPad);
        if (!_padMoved)
        {
            var distance = Math.Max(Math.Abs(point.X - _padStart.X), Math.Abs(point.Y - _padStart.Y));
            if (distance < PadClickSlop)
                return;
            _padMoved = true;
        }

        var dx = (int)Math.Round((point.X - _padLast.X) * PadGain);
        var dy = (int)Math.Round((point.Y - _padLast.Y) * PadGain);
        _padLast = point;
        if (dx != 0 || dy != 0)
            Try(() => Client?.PointerMove(dx, dy));
        e.Handled = true;
    }

    private void OnPadReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_padDown)
            return;

        _padDown = false;
        e.Pointer.Capture(null);
        if (!_padMoved)
            Try(() => Client?.PointerClick());
        e.Handled = true;
    }

    private void OnPadWheel(object? sender, PointerWheelEventArgs e)
    {
        var sign = Math.Sign(e.Delta.Y);
        if (sign == 0)
            return;

        Try(() => Client?.PointerScroll(0, sign));
        e.Handled = true;
    }

    // ---------------- Digitar na TV ----------------

    private async Task SendTextAsync()
    {
        var text = TypeBox.Text ?? string.Empty;
        if (text.Length == 0)
            return;

        await RunClientAsync(c => c.InsertTextAsync(text));
        TypeBox.Text = string.Empty;
    }

    // ---------------- Links e apps ----------------

    /// <summary>Abre o link copiado na área de transferência; se não for um link, mostra o aviso.</summary>
    private async Task OpenClipboardLinkAsync()
    {
        string? text = null;
        try
        {
            var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
            if (clipboard is not null)
                text = await clipboard.GetTextAsync();
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao ler a área de transferência.", ex);
        }

        var url = text?.Trim() ?? string.Empty;
        var isLink = url.StartsWith("http", StringComparison.OrdinalIgnoreCase);
        ClipboardNotice.IsVisible = !isLink;
        if (isLink)
            await RunClientAsync(c => c.OpenUrlAsync(url));
    }

    private async Task OpenTypedUrlAsync()
    {
        var url = UrlBox.Text?.Trim() ?? string.Empty;
        if (url.Length == 0)
            return;
        await RunClientAsync(c => c.OpenUrlAsync(url));
    }

    /// <summary>Lista os apps da TV; cada linha tem o botão Abrir.</summary>
    private async Task LoadAppsAsync()
    {
        IReadOnlyList<TvApp> apps = Array.Empty<TvApp>();
        var client = Client;
        if (client is not null)
        {
            try
            {
                apps = await client.ListAppsAsync();
            }
            catch (Exception ex)
            {
                Log.Error("Falha ao listar os apps da TV.", ex);
            }
        }

        AppsList.Children.Clear();
        foreach (var app in apps)
            AppsList.Children.Add(BuildAppRow(app));
        AppsEmptyText.IsVisible = apps.Count == 0;
    }

    private Border BuildAppRow(TvApp app)
    {
        var id = app.Id;
        var title = new TextBlock { Text = app.Title, VerticalAlignment = VerticalAlignment.Center };
        var open = new Button
        {
            Content = Loc.Instance["tv.apps.open"],
            Classes = { "tile" },
            VerticalAlignment = VerticalAlignment.Center
        };
        open.Click += async (_, _) => await RunClientAsync(c => c.LaunchAppAsync(id));

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(title);
        Grid.SetColumn(open, 1);
        grid.Children.Add(open);
        return new Border { Classes = { "row" }, Child = grid };
    }

    // ---------------- Mouse e teclado do PC na TV ----------------

    /// <summary>Liga/desliga a borda ou troca o lado. Se o controlador recusar, volta a seleção ao que ele tem.</summary>
    private void OnEdgeChanged()
    {
        if (_loading)
            return;

        var tv = Tv;
        var side = SelectedSide();
        if (tv is null || side is null)
            return;

        var enabled = EdgeCheck.IsChecked == true;
        bool accepted;
        try
        {
            accepted = tv.SetEdge(enabled, side.Value);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao configurar a borda da TV.", ex);
            accepted = false;
        }

        Refresh();
        if (!accepted && string.IsNullOrEmpty(tv.ErrorText))
        {
            ErrorLabel.Text = Loc.Instance["tv.err.side_conflict"];
            ErrorLabel.IsVisible = true;
        }
    }

    // ---------------- Auxiliares ----------------

    /// <summary>Pergunta antes de esquecer a TV: apagar exige parear de novo, com aceite na tela dela.</summary>
    private async Task ConfirmForgetAsync(string? host, string? name)
    {
        if (string.IsNullOrEmpty(host))
            return;
        var confirmed = await SavedPairsView.ConfirmAsync(
            this,
            Loc.Instance["tv.forget.title"],
            Loc.Instance.Format("tv.forget.text", string.IsNullOrEmpty(name) ? host : name));
        if (confirmed)
            await RunTvAsync(tv => tv.ForgetAsync(host));
    }

    /// <summary>Executa uma ação do controlador da TV sem deixar a exceção derrubar a UI.</summary>
    private static async Task RunTvAsync(Func<TvController, Task> action)
    {
        var tv = Tv;
        if (tv is null)
            return;

        try
        {
            await action(tv);
        }
        catch (Exception ex)
        {
            Log.Error("Falha na ação da TV.", ex);
        }
    }

    /// <summary>Executa um comando do cliente da TV sem deixar a exceção derrubar a UI.</summary>
    private static async Task RunClientAsync(Func<ITvClient, Task> action)
    {
        var client = Client;
        if (client is null)
            return;

        try
        {
            await action(client);
        }
        catch (Exception ex)
        {
            Log.Error("Falha no comando da TV.", ex);
        }
    }

    /// <summary>Executa um comando síncrono do cliente da TV sem deixar a exceção derrubar a UI.</summary>
    private static void Try(Action action)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            Log.Error("Falha no comando da TV.", ex);
        }
    }
}

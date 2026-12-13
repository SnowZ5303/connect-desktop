using System.Globalization;
using Avalonia.Controls;
using Avalonia.Media.Imaging;
using ConnectDesktop.App.Services;
using ConnectDesktop.Core.Phone;
using QRCoder;

namespace ConnectDesktop.App.Views;

/// <summary>
/// Tela "Celular": liga o visualizador web (QR code, endereço e código de 6 dígitos)
/// e lista os celulares autorizados, com o botão Revogar.
/// </summary>
public partial class PhoneView : UserControl
{
    private const int QrPixelsPerModule = 10;

    private bool _loading;
    private string? _qrUrl;

    private static PhoneController? Phone => App.Controller?.Phone;

    public PhoneView()
    {
        InitializeComponent();

        EnableSwitch.IsCheckedChanged += async (_, _) => await OnEnableChangedAsync();
        RegenerateButton.Click += (_, _) => Phone?.RegenerateCode();

        AttachedToVisualTree += (_, _) => Subscribe();
        DetachedFromVisualTree += (_, _) => Unsubscribe();
    }

    // ---------------- Assinaturas e atualização da tela ----------------

    private void Subscribe()
    {
        var phone = Phone;
        if (phone is not null)
            phone.Changed += Refresh;
        Loc.Instance.LanguageChanged += OnLanguageChanged;
        Refresh();
    }

    private void Unsubscribe()
    {
        var phone = Phone;
        if (phone is not null)
            phone.Changed -= Refresh;
        Loc.Instance.LanguageChanged -= OnLanguageChanged;
    }

    private void OnLanguageChanged() => Refresh();

    /// <summary>Atualiza todos os cartões a partir do estado do PhoneController.</summary>
    private void Refresh()
    {
        var phone = Phone;
        var enabled = App.Controller?.Settings.PhoneEnabled ?? false;
        var running = phone?.IsRunning ?? false;

        _loading = true;
        try
        {
            EnableSwitch.IsChecked = enabled;
        }
        finally
        {
            _loading = false;
        }

        var error = phone?.ErrorText;
        ErrorLabel.Text = error ?? string.Empty;
        ErrorLabel.IsVisible = !string.IsNullOrEmpty(error);

        OnPanel.IsVisible = running;
        if (phone is not null && running)
        {
            RefreshAddresses(phone);
            CodeText.Text = phone.Auth.CurrentCode;
            ConnectedText.Text = Loc.Instance.Format("phone.connected", phone.ConnectedCount);
        }

        RebuildDevices(phone?.Auth.Devices ?? Array.Empty<PhoneDeviceInfo>());
    }

    /// <summary>Mostra o endereço principal (com QR code) e os outros endereços deste PC.</summary>
    private void RefreshAddresses(PhoneController phone)
    {
        var urls = phone.Urls;
        var primary = urls.FirstOrDefault();
        UrlText.Text = primary ?? string.Empty;

        OtherUrlsPanel.Children.Clear();
        var others = urls.Skip(1).ToList();
        if (others.Count > 0)
        {
            var header = new TextBlock { Text = Loc.Instance["phone.url.others"] };
            header.Classes.Add("muted");
            OtherUrlsPanel.Children.Add(header);
            foreach (var url in others)
            {
                OtherUrlsPanel.Children.Add(new SelectableTextBlock { Text = url, FontSize = 14 });
            }
        }

        if (primary == _qrUrl)
            return;

        (QrImage.Source as IDisposable)?.Dispose();
        QrImage.Source = primary is null ? null : BuildQr(primary);
        _qrUrl = primary;
    }

    /// <summary>Gera o QR code do endereço como bitmap. Nunca lança: em erro devolve null.</summary>
    private static Bitmap? BuildQr(string text)
    {
        try
        {
            using var generator = new QRCodeGenerator();
            using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);
            var png = new PngByteQRCode(data).GetGraphic(QrPixelsPerModule);
            using var stream = new MemoryStream(png);
            return new Bitmap(stream);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao gerar o QR code do celular.", ex);
            return null;
        }
    }

    /// <summary>Lista os celulares autorizados, com o botão Revogar em cada um.</summary>
    private void RebuildDevices(IReadOnlyList<PhoneDeviceInfo> devices)
    {
        DevicesList.Children.Clear();
        foreach (var device in devices)
            DevicesList.Children.Add(BuildDeviceRow(device));
        DevicesEmptyText.IsVisible = devices.Count == 0;
    }

    private Border BuildDeviceRow(PhoneDeviceInfo device)
    {
        var name = new TextBlock { Text = device.Name, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        name.Classes.Add("rowTitle");

        var lastSeen = device.LastSeenUtc is { } seen ? FormatDate(seen) : Loc.Instance["phone.devices.never"];
        var info = new StackPanel { Spacing = 4 };
        info.Children.Add(name);
        info.Children.Add(MutedText(Loc.Instance.Format("phone.devices.authorized", FormatDate(device.AuthorizedAtUtc))));
        info.Children.Add(MutedText(Loc.Instance.Format("phone.devices.lastSeen", lastSeen)));

        var id = device.Id;
        var revoke = new Button { Content = Loc.Instance["phone.devices.revoke"], MinWidth = 130, VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
        revoke.Classes.Add("tile");
        revoke.Click += (_, _) => Phone?.Revoke(id);

        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        grid.Children.Add(info);
        Grid.SetColumn(revoke, 1);
        grid.Children.Add(revoke);

        var row = new Border { Child = grid };
        row.Classes.Add("row");
        return row;
    }

    private static TextBlock MutedText(string text)
    {
        var block = new TextBlock { Text = text, TextWrapping = Avalonia.Media.TextWrapping.Wrap };
        block.Classes.Add("muted");
        return block;
    }

    private static string FormatDate(DateTime utc)
        => utc.ToLocalTime().ToString("g", CultureInfo.CurrentCulture);

    /// <summary>Liga ou desliga pelo botão. Ignora as mudanças feitas pelo próprio Refresh.</summary>
    private async Task OnEnableChangedAsync()
    {
        var phone = Phone;
        if (_loading || phone is null)
            return;

        var wanted = EnableSwitch.IsChecked == true;
        if (wanted == (App.Controller?.Settings.PhoneEnabled ?? false))
            return;

        try
        {
            await phone.SetEnabledAsync(wanted);
        }
        catch (Exception ex)
        {
            Log.Error("Falha ao ligar ou desligar o celular pela tela.", ex);
        }
    }
}

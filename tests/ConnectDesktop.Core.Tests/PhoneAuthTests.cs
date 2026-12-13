using System.Net;
using System.Security.Cryptography;
using System.Text;
using ConnectDesktop.Core.Phone;
using ConnectDesktop.Core.Settings;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class PhoneAuthTests
{
    [Fact]
    public void Codigo_tem_seis_digitos()
    {
        var auth = new PhoneAuth(new AppSettings(), () => { });

        Assert.Matches("^[0-9]{6}$", auth.CurrentCode);
    }

    [Fact]
    public void Par_certo_devolve_token_e_salva_so_o_hash()
    {
        var settings = new AppSettings();
        int saves = 0;
        var auth = new PhoneAuth(settings, () => saves++);
        string code = auth.CurrentCode;

        (string Token, string Id)? paired = auth.TryPair(code, "Galaxy S23", IPAddress.Loopback, out int locked);

        Assert.True(paired.HasValue);
        Assert.Equal(0, locked);
        Assert.Equal(1, saves);
        PhoneDeviceRecord record = Assert.Single(settings.PhoneDevices);
        Assert.Equal(paired.Value.Id, record.Id);
        Assert.Equal("Galaxy S23", record.Name);
        Assert.NotEqual(paired.Value.Token, record.TokenHash);
        Assert.Equal(Hash(paired.Value.Token), record.TokenHash);
        Assert.NotNull(auth.Validate(paired.Value.Token));
    }

    [Fact]
    public void Codigo_errado_devolve_null_sem_bloquear()
    {
        var settings = new AppSettings();
        var auth = new PhoneAuth(settings, () => { });

        var result = auth.TryPair(WrongCode(auth), "Celular X", IPAddress.Loopback, out int locked);

        Assert.Null(result);
        Assert.Equal(0, locked);
        Assert.Empty(settings.PhoneDevices);
    }

    [Fact]
    public void Cinco_erros_seguidos_bloqueiam_e_nem_o_codigo_certo_passa()
    {
        var auth = new PhoneAuth(new AppSettings(), () => { });
        string wrong = WrongCode(auth);

        for (int i = 0; i < 4; i++)
        {
            var early = auth.TryPair(wrong, "X", IPAddress.Loopback, out int lockedEarly);
            Assert.Null(early);
            Assert.Equal(0, lockedEarly);
        }

        var fifth = auth.TryPair(wrong, "X", IPAddress.Loopback, out int locked);
        Assert.Null(fifth);
        Assert.True(locked > 0);

        var blocked = auth.TryPair(auth.CurrentCode, "X", IPAddress.Loopback, out int stillLocked);
        Assert.Null(blocked);
        Assert.True(stillLocked > 0);
    }

    [Fact]
    public void Revoke_remove_o_celular_e_invalida_o_token()
    {
        var settings = new AppSettings();
        var auth = new PhoneAuth(settings, () => { });
        int changes = 0;
        auth.Changed += () => changes++;
        var paired = auth.TryPair(auth.CurrentCode, "Celular X", IPAddress.Loopback, out _);
        Assert.True(paired.HasValue);
        int before = changes;

        auth.Revoke(paired!.Value.Id);

        Assert.Null(auth.Validate(paired.Value.Token));
        Assert.Empty(settings.PhoneDevices);
        Assert.Empty(auth.Devices);
        Assert.True(changes > before);
    }

    [Fact]
    public void Validate_recusa_token_vazio_ou_falso()
    {
        var auth = new PhoneAuth(new AppSettings(), () => { });

        Assert.Null(auth.Validate(null));
        Assert.Null(auth.Validate(""));
        Assert.Null(auth.Validate("token-falso"));
    }

    private static string WrongCode(PhoneAuth auth) => auth.CurrentCode == "000000" ? "111111" : "000000";

    private static string Hash(string token) =>
        Convert.ToBase64String(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}

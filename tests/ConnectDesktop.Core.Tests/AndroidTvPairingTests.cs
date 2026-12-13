using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using ConnectDesktop.Core.Tv.AndroidTv;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class AndroidTvPairingTests
{
    [Fact]
    public void Credencial_gerada_importa_com_chave_privada()
    {
        using var cert = AndroidTvPairing.ImportCredential(AndroidTvPairing.CreateCredential());

        Assert.True(cert.HasPrivateKey);
        Assert.Equal("CN=ConnectDesktop", cert.Subject);
        Assert.True(cert.NotAfter > DateTime.UtcNow.AddYears(9));
        Assert.Equal(2048, cert.GetRSAPublicKey()!.KeySize);
    }

    [Fact]
    public void Importar_a_mesma_credencial_duas_vezes_da_a_mesma_chave_publica()
    {
        var credential = AndroidTvPairing.CreateCredential();
        using var first = AndroidTvPairing.ImportCredential(credential);
        using var second = AndroidTvPairing.ImportCredential(credential);

        Assert.Equal(Modulus(first), Modulus(second));
    }

    [Fact]
    public void Segredo_bate_com_o_calculo_de_referencia()
    {
        using var client = AndroidTvPairing.ImportCredential(AndroidTvPairing.CreateCredential());
        using var server = AndroidTvPairing.ImportCredential(AndroidTvPairing.CreateCredential());

        var secret = AndroidTvPairing.ComputeSecret(client, server, "1A2B3C");

        Assert.Equal(ReferenceSecret(client, server, Convert.FromHexString("2B3C")), secret);
        Assert.Equal(32, secret.Length);
    }

    [Fact]
    public void Segredo_muda_quando_os_dois_ultimos_bytes_do_codigo_mudam()
    {
        using var client = AndroidTvPairing.ImportCredential(AndroidTvPairing.CreateCredential());
        using var server = AndroidTvPairing.ImportCredential(AndroidTvPairing.CreateCredential());

        var first = AndroidTvPairing.ComputeSecret(client, server, "1A2B3C");
        var second = AndroidTvPairing.ComputeSecret(client, server, "1A2B3D");

        Assert.NotEqual(first, second);
    }

    [Fact]
    public void Primeiro_byte_confere_com_os_dois_primeiros_digitos()
    {
        var hash = new byte[32];
        hash[0] = 0x1A;

        Assert.True(AndroidTvPairing.CodeMatches(hash, "1A2B3C"));
        Assert.True(AndroidTvPairing.CodeMatches(hash, "1a2b3c"));
        Assert.False(AndroidTvPairing.CodeMatches(hash, "1B2B3C"));
    }

    [Theory]
    [InlineData("1A2B3")]
    [InlineData("1A2B3G")]
    [InlineData("")]
    public void Codigo_com_formato_invalido_nao_confere(string code)
    {
        var hash = new byte[32];

        Assert.False(AndroidTvPairing.CodeMatches(hash, code));
        Assert.False(AndroidTvPairing.IsValidCode(code));
    }

    [Fact]
    public void Codigo_invalido_lanca_ao_calcular_segredo()
    {
        using var client = AndroidTvPairing.ImportCredential(AndroidTvPairing.CreateCredential());
        using var server = AndroidTvPairing.ImportCredential(AndroidTvPairing.CreateCredential());

        Assert.Throws<ArgumentException>(() => AndroidTvPairing.ComputeSecret(client, server, "XYZ"));
    }

    [Fact]
    public void Primeiro_byte_do_segredo_calculado_confere_com_o_proprio_codigo()
    {
        using var client = AndroidTvPairing.ImportCredential(AndroidTvPairing.CreateCredential());
        using var server = AndroidTvPairing.ImportCredential(AndroidTvPairing.CreateCredential());
        var secret = AndroidTvPairing.ComputeSecret(client, server, "000000");

        var code = secret[0].ToString("X2") + "0000";

        Assert.True(AndroidTvPairing.CodeMatches(secret, code));
    }

    [Fact]
    public void Pairing_request_tem_servico_cliente_e_versao()
    {
        var msg = AndroidTvPairing.ParseOuter(AndroidTvPairing.BuildPairingRequest());

        Assert.Equal(2, msg.Int32(1));
        Assert.Equal(200, msg.Int32(2));
        Assert.True(AndroidTvPairing.IsOk(msg));
        var request = msg.Message(AndroidTvPairing.FieldPairingRequest);
        Assert.NotNull(request);
        Assert.Equal("atvremote", request!.String(1));
        Assert.Equal("Connect Desktop", request.String(2));
    }

    [Fact]
    public void Options_pede_hexadecimal_com_6_simbolos_e_papel_input()
    {
        var msg = AndroidTvPairing.ParseOuter(AndroidTvPairing.BuildOptions());

        var options = msg.Message(AndroidTvPairing.FieldOptions);
        Assert.NotNull(options);
        var input = options!.Message(1);
        Assert.NotNull(input);
        Assert.Equal(3, input!.Int32(1));
        Assert.Equal(6, input.Int32(2));
        Assert.Equal(3, options.Message(2)!.Int32(1));
        Assert.Equal(1, options.Int32(3));
    }

    [Fact]
    public void Configuration_tem_encoding_e_papel_cliente()
    {
        var msg = AndroidTvPairing.ParseOuter(AndroidTvPairing.BuildConfiguration());

        var configuration = msg.Message(AndroidTvPairing.FieldConfiguration);
        Assert.NotNull(configuration);
        Assert.Equal(3, configuration!.Message(1)!.Int32(1));
        Assert.Equal(6, configuration.Message(1)!.Int32(2));
        Assert.Equal(1, configuration.Int32(2));
    }

    [Fact]
    public void Secret_leva_o_segredo_no_campo_bytes()
    {
        var secret = new byte[] { 1, 2, 3, 4 };

        var msg = AndroidTvPairing.ParseOuter(AndroidTvPairing.BuildSecret(secret));

        Assert.Equal(secret, msg.Message(AndroidTvPairing.FieldSecret)!.Bytes(1));
    }

    [Fact]
    public void Status_diferente_de_200_nao_e_ok()
    {
        var bytes = new ProtoWriter().WriteInt32(1, 2).WriteInt32(2, 400).ToArray();

        Assert.False(AndroidTvPairing.IsOk(AndroidTvPairing.ParseOuter(bytes)));
    }

    private static byte[] Modulus(X509Certificate2 cert)
    {
        using var rsa = cert.GetRSAPublicKey()!;
        return rsa.ExportParameters(false).Modulus!;
    }

    private static byte[] ReferenceSecret(X509Certificate2 client, X509Certificate2 server, byte[] suffix)
    {
        var cp = Public(client);
        var sp = Public(server);
        using var ms = new MemoryStream();
        ms.Write(cp.Modulus);
        ms.Write(cp.Exponent);
        ms.Write(sp.Modulus);
        ms.Write(sp.Exponent);
        ms.Write(suffix);
        return SHA256.HashData(ms.ToArray());
    }

    private static (byte[] Modulus, byte[] Exponent) Public(X509Certificate2 cert)
    {
        using var rsa = cert.GetRSAPublicKey()!;
        var p = rsa.ExportParameters(false);
        return (Trim(p.Modulus!), Trim(p.Exponent!));
    }

    private static byte[] Trim(byte[] value)
    {
        int start = 0;
        while (start < value.Length && value[start] == 0)
            start++;
        return value[start..];
    }
}

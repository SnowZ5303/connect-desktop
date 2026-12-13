// Dono: g15. Pareamento do Android TV Remote v2: certificado do cliente (PKCS#12 em base64), mensagens do
// pareamento (OuterMessage) e cálculo do segredo a partir do código de 6 caracteres hexadecimais mostrado na TV.
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace ConnectDesktop.Core.Tv.AndroidTv;

public static class AndroidTvPairing
{
    /// <summary>Nome do serviço enviado no pairing_request.</summary>
    public const string ServiceName = "atvremote";
    /// <summary>Nome do cliente mostrado na TV.</summary>
    public const string ClientName = "Connect Desktop";
    /// <summary>Versão do protocolo no OuterMessage.</summary>
    public const int ProtocolVersion = 2;
    /// <summary>Status 200 = OK.</summary>
    public const int StatusOk = 200;
    /// <summary>Tamanho do código mostrado na TV (hexadecimal).</summary>
    public const int CodeLength = 6;

    // Campos do OuterMessage.
    public const int FieldPairingRequest = 10;
    public const int FieldPairingRequestAck = 11;
    public const int FieldOptions = 20;
    public const int FieldConfiguration = 30;
    public const int FieldConfigurationAck = 31;
    public const int FieldSecret = 40;
    public const int FieldSecretAck = 41;

    /// <summary>Cria um certificado autoassinado (RSA 2048, CN=ConnectDesktop, 10 anos) e devolve o PKCS#12 sem senha em base64.</summary>
    public static string CreateCredential()
    {
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest("CN=ConnectDesktop", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var notBefore = DateTimeOffset.UtcNow.AddDays(-1);
        using var cert = request.CreateSelfSigned(notBefore, notBefore.AddYears(10));
        return Convert.ToBase64String(cert.Export(X509ContentType.Pfx));
    }

    /// <summary>
    /// Importa a credencial (PKCS#12 sem senha em base64). Reimporta o PFX para o certificado ficar com a chave
    /// utilizável pelo SslStream no Windows. Usa só Exportable: com EphemeralKeySet o SslStream falha nos dois lados
    /// ("platform does not support ephemeral keys" no servidor e credenciais não reconhecidas no cliente).
    /// </summary>
    public static X509Certificate2 ImportCredential(string credentialBase64)
    {
        const X509KeyStorageFlags flags = X509KeyStorageFlags.Exportable;
        using var first = new X509Certificate2(Convert.FromBase64String(credentialBase64), (string?)null, flags);
        return new X509Certificate2(first.Export(X509ContentType.Pfx), (string?)null, flags);
    }

    /// <summary>Código válido: 6 caracteres hexadecimais.</summary>
    public static bool IsValidCode(string code) =>
        code.Length == CodeLength && code.All(Uri.IsHexDigit);

    /// <summary>
    /// Segredo = SHA256(clientModulus ‖ clientExponent ‖ serverModulus ‖ serverExponent ‖ bytes(code[2..6] em hex)).
    /// Módulo e expoente são big-endian sem zeros à esquerda.
    /// </summary>
    public static byte[] ComputeSecret(X509Certificate2 clientCert, X509Certificate2 serverCert, string code)
    {
        if (!IsValidCode(code))
            throw new ArgumentException("O código do pareamento deve ter 6 caracteres hexadecimais.", nameof(code));

        var (clientModulus, clientExponent) = RsaPublic(clientCert);
        var (serverModulus, serverExponent) = RsaPublic(serverCert);
        var suffix = Convert.FromHexString(code.Substring(2, 4));

        using var buffer = new MemoryStream();
        buffer.Write(clientModulus);
        buffer.Write(clientExponent);
        buffer.Write(serverModulus);
        buffer.Write(serverExponent);
        buffer.Write(suffix);
        return SHA256.HashData(buffer.ToArray());
    }

    /// <summary>Confere o primeiro byte do segredo com os dois primeiros caracteres do código. False se o código for inválido.</summary>
    public static bool CodeMatches(byte[] secretHash, string code)
    {
        if (!IsValidCode(code))
            return false;
        return secretHash[0] == Convert.ToByte(code.Substring(0, 2), 16);
    }

    /// <summary>pairing_request: service_name "atvremote" e client_name "Connect Desktop".</summary>
    public static byte[] BuildPairingRequest() =>
        Outer(FieldPairingRequest, new ProtoWriter().WriteString(1, ServiceName).WriteString(2, ClientName));

    /// <summary>options: entrada e saída em HEXADECIMAL com 6 símbolos, papel preferido INPUT.</summary>
    public static byte[] BuildOptions() =>
        Outer(FieldOptions, new ProtoWriter()
            .WriteMessage(1, HexEncoding())
            .WriteMessage(2, HexEncoding())
            .WriteInt32(3, 1));

    /// <summary>configuration: encoding HEXADECIMAL com 6 símbolos e client_role INPUT.</summary>
    public static byte[] BuildConfiguration() =>
        Outer(FieldConfiguration, new ProtoWriter()
            .WriteMessage(1, HexEncoding())
            .WriteInt32(2, 1));

    /// <summary>secret: envia o segredo calculado.</summary>
    public static byte[] BuildSecret(byte[] secret) =>
        Outer(FieldSecret, new ProtoWriter().WriteBytes(1, secret));

    /// <summary>Lê uma mensagem recebida (sem o prefixo de tamanho).</summary>
    public static ProtoMessage ParseOuter(byte[] data) => ProtoMessage.Parse(data);

    /// <summary>True se o status da mensagem for 200.</summary>
    public static bool IsOk(ProtoMessage message) => message.Int32(2) == StatusOk;

    private static ProtoWriter HexEncoding() => new ProtoWriter().WriteInt32(1, 3).WriteInt32(2, CodeLength);

    private static byte[] Outer(int field, ProtoWriter body) =>
        new ProtoWriter()
            .WriteInt32(1, ProtocolVersion)
            .WriteInt32(2, StatusOk)
            .WriteMessage(field, body)
            .ToArray();

    private static (byte[] Modulus, byte[] Exponent) RsaPublic(X509Certificate2 cert)
    {
        using var rsa = cert.GetRSAPublicKey() ?? throw new InvalidOperationException("Certificado sem chave RSA.");
        var parameters = rsa.ExportParameters(false);
        return (TrimLeadingZeros(parameters.Modulus!), TrimLeadingZeros(parameters.Exponent!));
    }

    private static byte[] TrimLeadingZeros(byte[] value)
    {
        int start = 0;
        while (start < value.Length && value[start] == 0)
            start++;
        return value[start..];
    }
}

namespace ConnectDesktop.Core.Tv.WebOsApp;

/// <summary>Arquivo de um app webOS: caminho relativo com "/" (só ASCII, ex.: "index.html") e conteúdo.</summary>
public sealed record WebOsAppFile(string Path, byte[] Content);

/// <summary>Etapas da instalação, na ordem em que acontecem.</summary>
public enum WebOsInstallStep
{
    /// <summary>Baixando a chave do Key Server da TV (porta 9991).</summary>
    GettingKey,
    /// <summary>Abrindo a conexão SSH com a TV (porta 9922).</summary>
    Connecting,
    /// <summary>Enviando o pacote.</summary>
    Uploading,
    /// <summary>A TV está instalando.</summary>
    Installing,
    /// <summary>Instalado.</summary>
    Done
}

/// <summary>Motivo da falha, para a tela mostrar o que o usuário precisa fazer.</summary>
public enum WebOsInstallError
{
    /// <summary>Key Server desligado (porta 9991 recusada ou sem a chave).</summary>
    KeyServerOff,
    /// <summary>Modo Desenvolvedor desligado (porta 9922 recusada).</summary>
    DevModeOff,
    /// <summary>Passphrase errada (não abre a chave) ou chave recusada pela TV.</summary>
    WrongPassphrase,
    /// <summary>TV não respondeu a tempo.</summary>
    Unreachable,
    /// <summary>A TV recusou o pacote; o texto dela vai em Message.</summary>
    InstallFailed
}

public sealed class WebOsInstallException : Exception
{
    public WebOsInstallException(WebOsInstallError error, string message, Exception? inner = null)
        : base(message, inner) => Error = error;

    public WebOsInstallError Error { get; }
}

/// <summary>Instala um app na TV LG pelo Modo Desenvolvedor oficial (mesmo caminho do ares-install).</summary>
public interface IWebOsInstaller
{
    /// <summary>Lança WebOsInstallException nas falhas e OperationCanceledException se cancelado.</summary>
    Task InstallAsync(string host, string passphrase, string appId, byte[] ipk,
        IProgress<WebOsInstallStep>? progress = null, CancellationToken ct = default);
}

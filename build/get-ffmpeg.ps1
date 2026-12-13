param(
    [Parameter(Mandatory = $true)][string]$Dest,
    [switch]$Force
)

# Baixa o FFmpeg (build LGPL com NVENC, de BtbN/FFmpeg-Builds) e copia so o
# ffmpeg.exe e a licenca para a pasta informada. Compativel com PowerShell 5.1.

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'

$url = 'https://github.com/BtbN/FFmpeg-Builds/releases/download/latest/ffmpeg-master-latest-win64-lgpl.zip'

try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

    $Dest = [System.IO.Path]::GetFullPath($Dest)
    $exeDest = Join-Path $Dest 'ffmpeg.exe'
    $licenseDest = Join-Path $Dest 'LICENSE-FFmpeg.txt'

    if ((Test-Path $exeDest) -and -not $Force) {
        Write-Host "ffmpeg.exe ja existe em $exeDest (use -Force para baixar de novo)."
    }
    else {
        if (-not (Test-Path $Dest)) {
            New-Item -ItemType Directory -Path $Dest -Force | Out-Null
        }

        $workDir = Join-Path ([System.IO.Path]::GetTempPath()) ('ffmpeg-' + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $workDir -Force | Out-Null

        try {
            $zipPath = Join-Path $workDir 'ffmpeg.zip'
            $extractDir = Join-Path $workDir 'extract'

            Write-Host "Baixando FFmpeg de $url ..."
            Invoke-WebRequest -Uri $url -OutFile $zipPath -UseBasicParsing

            Write-Host 'Extraindo...'
            Expand-Archive -Path $zipPath -DestinationPath $extractDir -Force

            $binDir = Get-ChildItem -Path $extractDir -Directory -Recurse -Filter 'bin' | Select-Object -First 1
            if (-not $binDir) { throw 'Pasta bin nao encontrada no zip do FFmpeg.' }
            $srcExe = Join-Path $binDir.FullName 'ffmpeg.exe'
            if (-not (Test-Path $srcExe)) { throw "ffmpeg.exe nao encontrado em $($binDir.FullName)." }

            $srcLicense = Get-ChildItem -Path $extractDir -Filter 'LICENSE.txt' -Recurse | Select-Object -First 1
            if (-not $srcLicense) { throw 'LICENSE.txt nao encontrado no zip do FFmpeg.' }

            Copy-Item -Path $srcExe -Destination $exeDest -Force
            Copy-Item -Path $srcLicense.FullName -Destination $licenseDest -Force
            Write-Host "Copiado: $exeDest"
            Write-Host "Copiado: $licenseDest"
        }
        finally {
            Remove-Item -Path $workDir -Recurse -Force -ErrorAction SilentlyContinue
        }
    }

    if (-not (Test-Path $exeDest)) { throw "ffmpeg.exe nao foi gerado em $exeDest." }

    $versionOutput = @(& $exeDest -version 2>&1)
    if ($LASTEXITCODE -ne 0) { throw "ffmpeg.exe nao executou (codigo $LASTEXITCODE)." }
    Write-Host ("Versao: " + [string]$versionOutput[0])
    exit 0
}
catch {
    Write-Error ("Falha ao obter o FFmpeg: " + $_.Exception.Message)
    exit 1
}

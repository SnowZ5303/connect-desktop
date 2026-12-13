using ConnectDesktop.Core.Cast;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class FfmpegVideoSourceTests
{
    [Fact]
    public void BuildArgs_1080p60_nvenc_usa_12_Mbps_e_nao_escala()
    {
        string args = FfmpegVideoSource.BuildArgs(CastPreset.P1080p60, "h264_nvenc");

        Assert.Contains("framerate=60", args);
        Assert.Contains("-b:v 12000k", args);
        Assert.Contains("-g 120", args);
        Assert.DoesNotContain("scale_d3d11", args);
    }

    [Fact]
    public void BuildArgs_720p60_escala_com_scale_d3d11()
    {
        string args = FfmpegVideoSource.BuildArgs(CastPreset.P720p60, "h264_nvenc");

        Assert.Contains("scale_d3d11=width=1280:height=720", args);
    }

    [Fact]
    public void BuildArgs_media_foundation_usa_hwdownload_e_encoder_mf()
    {
        string args = FfmpegVideoSource.BuildArgs(CastPreset.P1080p60, "h264_mf");

        Assert.Contains("hwdownload", args);
        Assert.Contains("-c:v h264_mf", args);
    }

    [Fact]
    public void Find_retorna_caminho_da_variavel_de_ambiente()
    {
        string temp = Path.GetTempFileName();
        string? anterior = Environment.GetEnvironmentVariable(FfmpegLocator.EnvVar);
        try
        {
            Environment.SetEnvironmentVariable(FfmpegLocator.EnvVar, temp);

            Assert.Equal(temp, FfmpegLocator.Find());
        }
        finally
        {
            Environment.SetEnvironmentVariable(FfmpegLocator.EnvVar, anterior);
            File.Delete(temp);
        }
    }

    [Fact]
    public async Task StartAsync_com_caminho_inexistente_lanca_CastUnavailableException()
    {
        string caminho = Path.Combine(Path.GetTempPath(), "connectdesktop-sem-ffmpeg", "ffmpeg.exe");
        await using var source = new FfmpegVideoSource(caminho);

        await Assert.ThrowsAsync<CastUnavailableException>(() => source.StartAsync(CastPreset.P1080p60));
    }
}

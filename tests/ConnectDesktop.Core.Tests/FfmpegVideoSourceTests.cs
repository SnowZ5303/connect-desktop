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
        Assert.Contains("-delay 0", args);
    }

    [Fact]
    public void BuildArgs_nvenc_zera_lookahead_e_atraso_do_codificador()
    {
        string args = FfmpegVideoSource.BuildArgs(CastPreset.P1080p60, "h264_nvenc");

        Assert.Contains("-preset p1 -tune ull", args);
        Assert.Contains("-rc cbr", args);
        Assert.Contains("-bf 0", args);
        Assert.Contains("-delay 0 -rc-lookahead 0 -no-scenecut 1 -zerolatency 1", args);
    }

    [Fact]
    public void BuildArgs_entrada_e_saida_com_baixa_latencia()
    {
        string args = FfmpegVideoSource.BuildArgs(CastPreset.P1080p60, "h264_nvenc");

        Assert.Contains("-fflags nobuffer -flags low_delay -probesize 32 -analyzeduration 0 -f lavfi -i", args);
        Assert.Contains("-f mp4 -flush_packets 1 -muxdelay 0 -muxpreload 0", args);
        Assert.Contains("frag_every_frame", args);
        Assert.Contains("-frag_duration 1 pipe:1", args);
    }

    [Fact]
    public void CastPlayerPage_tem_controle_de_atraso_com_playbackRate_1_25()
    {
        string html = CastPlayerPage.Html(CastPreset.P1080p60);

        Assert.Contains("1.25", html);
        Assert.Contains("100)", html);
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

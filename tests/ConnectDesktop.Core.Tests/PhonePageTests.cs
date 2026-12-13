using ConnectDesktop.Core.Phone;
using Xunit;

namespace ConnectDesktop.Core.Tests;

public sealed class PhonePageTests
{
    [Fact]
    public void Html_contem_rotas_e_APIs_usadas_pela_pagina()
    {
        string html = PhonePage.Html();

        Assert.Contains("/api/pair", html);
        Assert.Contains("/ws/ctl", html);
        Assert.Contains("/ws/pc", html);
        Assert.Contains("/ws/tv", html);
        Assert.Contains("ManagedMediaSource", html);
        Assert.Contains("avc1.64002A", html);
        Assert.Contains("cd_token", html);
    }

    [Fact]
    public void Html_e_offline_sem_urls_absolutas()
    {
        string html = PhonePage.Html();

        Assert.DoesNotContain("http://", html);
        Assert.DoesNotContain("https://", html);
    }
}

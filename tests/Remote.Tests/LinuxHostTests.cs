using Remote.Host;
using Xunit;

namespace Remote.Tests;

public sealed class LinuxHostTests
{
    [Theory]
    [InlineData(":1.0", "unix:1", 8, 0u, null, true)]
    [InlineData(":1", ":0", 8, 8u, "seat0", false)]
    [InlineData(":1", null, 8, 8u, "seat0", true)]
    [InlineData(":1", null, 8, 7u, "seat0", false)]
    [InlineData(":1", null, 8, 8u, "seat1", false)]
    [InlineData(":80", null, 0, 0u, null, false)]
    public void IdentifiesThePhysicalSessionWhenLogindOmitsDisplay(string display, string? declared, int physicalVt,
        uint sessionVt, string? seat, bool expected) =>
        Assert.Equal(expected, LinuxDesktopAccess.MatchesDisplay(display, declared, physicalVt, sessionVt, seat));

    [Fact]
    public async Task GvfsStopsAtTheSharedFolderWhenProbingItsParents()
    {
        await using var dav = await DriveDavServer.Start(mountAtShare: true);
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = dav.Address };
        foreach (string path in new[] { "/", "/outside/" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Options, path);
            using var response = await http.SendAsync(request);
            Assert.Equal(System.Net.HttpStatusCode.NotFound, response.StatusCode);
            Assert.False(response.Headers.Contains("DAV"));
        }
    }

    [Theory]
    [InlineData(0x1d, 0, 29)]
    [InlineData(0x1d, 0x100, 97)]
    [InlineData(0x1c, 0x100, 96)]
    [InlineData(0x48, 0x8100, 103)]
    [InlineData(0x45, 0x200, 119)]
    [InlineData(0x5b, 0x100, 125)]
    [InlineData(0x7f, 0x100, 0)]
    public void TranslatesRdpScansIntoLinuxInputCodes(int scan, int flags, int expected) =>
        Assert.Equal(expected, LinuxDesktop.EvdevKey(scan, flags));
}

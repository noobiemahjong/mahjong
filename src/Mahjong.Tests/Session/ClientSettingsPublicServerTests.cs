using System.Text.Json;
using Mahjong.Session.Settings;
using Xunit;

namespace Mahjong.Tests.Session;

public sealed class ClientSettingsPublicServerTests
{
    [Theory]
    [InlineData("", true, "")]
    [InlineData("   ", true, "")]
    [InlineData("127.0.0.1:8080", true, "http://127.0.0.1:8080")]
    [InlineData("http://play.example.com:8080/", true, "http://play.example.com:8080")]
    [InlineData("https://play.example.com/", true, "https://play.example.com")]
    [InlineData("ftp://invalid.host", false, "")]
    [InlineData("http://", false, "")]
    public void TryNormalizePublicServerUrl_HandlesValidAndInvalidInputs(string input, bool expectedOk, string expectedNormalized)
    {
        bool ok = ClientSettingsData.TryNormalizePublicServerUrl(input, out string normalized);
        Assert.Equal(expectedOk, ok);
        Assert.Equal(expectedNormalized, normalized);
    }

    [Fact]
    public void Normalize_And_RoundTrip_PublicServerUrl()
    {
        var data = new ClientSettingsData(PublicServerUrl: "play.example.com:8080/").Normalize();
        Assert.Equal("http://play.example.com:8080", data.PublicServerUrl);

        string json = JsonSerializer.Serialize(data, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        ClientSettingsData? restored = JsonSerializer.Deserialize<ClientSettingsData>(json, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        Assert.NotNull(restored);
        Assert.Equal("http://play.example.com:8080", restored.Normalize().PublicServerUrl);

        var invalid = new ClientSettingsData(PublicServerUrl: "ftp://bad").Normalize();
        Assert.Equal(string.Empty, invalid.PublicServerUrl);
    }
}

using DeltaniumApi.Services;
using FluentAssertions;
using Xunit;

namespace DeltaniumApi.Tests.Services;

/// <summary>Profiles and follows go on chain as the user's signed request; Central checks the content before the fee.</summary>
public class SocialNetworkTxTests
{
    private const string A = "02aa", B = "02bb";
    private static bool Pk(string s) => s is A or B;

    [Theory]
    [InlineData("ProfileUpdate", "{\"id\":\"1\",\"data\":{\"profile\":{\"name\":\"An\",\"birthDate\":\"1990-02-03\"}}}", null, null)]
    [InlineData("ProfileUpdate", "{\"id\":\"1\"}", null, "data.profile")]
    [InlineData("ProfileUpdate", "{\"data\":{\"profile\":{\"kem\":\"AAAA\"}}}", null, "1568")]
    [InlineData("ProfileUpdate", "{\"data\":{\"profile\":{\"kem\":\"@@\"}}}", null, "base64")]
    [InlineData("ProfileUpdate", "{\"data\":{\"profile\":{\"birthDate\":\"03/02/1990\"}}}", null, "yyyy-MM-dd")]
    [InlineData("Follow", "{}", B, null)]
    [InlineData("Follow", "{}", "nope", "public key")]
    [InlineData("Unfollow", "{}", A, "itself")]
    public void Content_is_checked_like_the_Blockers_do(string type, string body, string? to, string? error)
    {
        var why = SocialNetworkTx.Check(type, A, to, body, Pk);
        if (error == null) why.Should().BeNull(); else why.Should().Contain(error);
    }

    [Fact]
    public void The_forwarded_tx_carries_the_users_signed_request()
    {
        var body = "{\"id\":\"t1\",\"type\":\"Follow\",\"from\":\"02aa\",\"to\":\"02bb\",\"fee\":1}";
        var tx = System.Text.Json.JsonSerializer.SerializeToElement(SocialNetworkTx.BuildSubmitBody("t1", "Follow", A, B, 1m, "1700000000", body, "sig"));
        tx.GetProperty("signPayload").GetString().Should().Be(SignatureAuthHelper.BuildSignedMessage("POST", "/api/tx/submit", "1700000000", body));
        tx.GetProperty("data").GetProperty("auth").GetProperty("body").GetString().Should().Be(body);
        tx.GetProperty("signature").GetString().Should().Be("sig");
        tx.GetProperty("fee").GetString().Should().Be("1.0000000000");
    }
}

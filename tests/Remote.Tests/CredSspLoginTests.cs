using System.Formats.Asn1;
using System.Net.Security;
using System.Security.Authentication;
using Remote.Core;
using Xunit;

namespace Remote.Tests;

public class CredSspLoginTests
{
    [Theory]
    [InlineData(2, 2)]
    [InlineData(3, 3)]
    [InlineData(4, 4)]
    [InlineData(5, 5)]
    [InlineData(6, 6)]
    [InlineData(7, 6)]
    public void NegotiatedVersionControlsBothDirectionsOfTheBinding(int advertised, int selected)
    {
        Assert.Equal(selected, CredSsp.SelectVersion(advertised, null));
        Assert.Equal(selected, CredSsp.SelectVersion(advertised, selected));
        byte[] nonce = new byte[32], key = [0xff, 0x23, 0x45];
        if (selected < 5)
        {
            Assert.Equal(key, CredSsp.BindingValue(selected, false, nonce, key));
            Assert.Equal(new byte[] { 0, 0x23, 0x45 }, CredSsp.BindingValue(selected, true, nonce, key));
            Assert.Equal(0xff, key[0]);
        }
        else
        {
            var server = CredSsp.BindingValue(selected, true, nonce, key);
            var client = CredSsp.BindingValue(selected, false, nonce, key);
            Assert.Equal(32, server.Length);
            Assert.False(server.SequenceEqual(client));
            nonce[31] = 1;
            Assert.False(server.SequenceEqual(CredSsp.BindingValue(selected, true, nonce, key)));
        }
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(-1, null)]
    [InlineData(4, 6)]
    [InlineData(6, 4)]
    [InlineData(2, 3)]
    public void RejectsInvalidOrInconsistentVersions(int advertised, int? selected) =>
        Assert.Throws<AuthenticationException>(() => CredSsp.SelectVersion(advertised, selected));

    private static MemoryStream Reply(long status)
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true))) writer.WriteInteger(6);
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 4, true))) writer.WriteInteger(status);
        }
        return new MemoryStream(writer.Encode());
    }

    [Theory]
    [InlineData(0xC000006Du, "可能是用户名或密码错误")]
    [InlineData(0xC000006Au, "密码错误，请重新输入密码")]
    [InlineData(0xC0000064u, "用户名不存在")]
    [InlineData(0xC0000234u, "账户已锁定")]
    [InlineData(0xC0000072u, "账户已被禁用")]
    [InlineData(0xC0000071u, "密码已过期")]
    [InlineData(0xC0000224u, "必须先更改密码")]
    [InlineData(0xC0000193u, "账户已过期")]
    [InlineData(0xC000015Bu, "登录权限")]
    [InlineData(0x8009030Cu, "可能是用户名或密码错误")]
    [InlineData(0xE1234567u, "服务器拒绝登录")]
    public void PreservesSignedAndUnsignedWindowsStatus(uint status, string reason)
    {
        foreach (long value in new long[] { status, unchecked((int)status) })
        {
            using var reply = Reply(value);
            var error = Assert.Throws<AuthenticationException>(() => CredSsp.ReadReply(reply));
            Assert.Contains(reason, error.Message);
            Assert.Contains($"0x{status:X8}", error.Message);
        }
    }

    [Fact]
    public void RejectsOutOfRangeErrorInsteadOfTruncatingItToAValidStatus()
    {
        using var malformed = Reply(0x1C000006AL);
        Assert.Throws<InvalidDataException>(() => CredSsp.ReadReply(malformed));
        using var success = Reply(0);
        Assert.Equal(6, CredSsp.ReadReply(success).Version);
    }
    private sealed class PeerAlertStream : MemoryStream
    {
        public override int Read(Span<byte> buffer) => throw new Org.BouncyCastle.Tls.TlsFatalAlertReceived(80);
    }
    [Fact]
    public void ProofStageAlertCarriesCorrelationTimeAndDoesNotInventALogonStatus()
    {
        using var stream = new PeerAlertStream();
        var error = Assert.Throws<AuthenticationException>(() => CredSsp.ReadProofReply(stream, new() { Host = "desk.test" }, 6, "TLS 1.2"));
        foreach (var part in new[] { "desk.test:3389", "TLS 1.2", "CredSSP 6", "internal_error(80)", "未返回 Windows 登录状态码", "UTC", "4625" })
            Assert.Contains(part, error.Message);
        Assert.DoesNotContain("密码错误", error.Message);
    }
    [Fact]
    public void ServerLogonStatusTakesPrecedenceOverAnEmptyNegotiationTokenList()
    {
        var writer = new AsnWriter(AsnEncodingRules.DER);
        using (writer.PushSequence())
        {
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 0, true))) writer.WriteInteger(6);
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 1, true))) using (writer.PushSequence()) { }
            using (writer.PushSequence(new Asn1Tag(TagClass.ContextSpecific, 4, true))) writer.WriteInteger(unchecked((int)0xc000006d));
        }
        using var stream = new MemoryStream(writer.Encode());
        var error = Assert.Throws<AuthenticationException>(() => CredSsp.ReadProofReply(stream, new() { Host = "desk.test" }, 6, "TLS 1.2"));
        Assert.Contains("0xC000006D", error.Message);
        Assert.DoesNotContain("internal_error", error.Message);
    }

    [Theory]
    [InlineData(NegotiateAuthenticationStatusCode.InvalidCredentials, "可能是用户名或密码错误")]
    [InlineData(NegotiateAuthenticationStatusCode.CredentialsExpired, "凭据已过期")]
    [InlineData(NegotiateAuthenticationStatusCode.BadBinding, "通道绑定")]
    public void LocalNegotiationReportsItsOwnStatus(NegotiateAuthenticationStatusCode status, string reason)
    {
        string message = CredSsp.NegotiationFailure(status).Message;
        Assert.Contains(reason, message);
        Assert.Contains(status.ToString(), message);
    }

    [Theory]
    [InlineData(@"LAB-PC\fixture", "", "LAB-PC", "fixture")]
    [InlineData(@"LAB-PC\fixture", "Lab-PC", "Lab-PC", "fixture")]
    [InlineData("fixture", "", "", "fixture")]
    [InlineData("fixture", "LAB-PC", "LAB-PC", "fixture")]
    [InlineData("fixture@lab.example", "", "", "fixture@lab.example")]
    public void PreservesAccountScopeAndTheExactPassword(string user, string domain, string expectedDomain, string expectedUser)
    {
        const string sample = "  Mock#09&中!  ";
        var options = new ConnectionOptions { Host = "127.0.0.1", User = user, Domain = domain, Password = sample };
        var credential = options.Credential();
        Assert.Equal(expectedDomain, credential.Domain);
        Assert.Equal(expectedUser, credential.UserName);
        Assert.Equal(sample, credential.Password);
    }

    [Fact]
    public void ConflictingDomainsDoNotAttemptALogin()
    {
        var options = new ConnectionOptions { Host = "127.0.0.1", User = @"LAB-A\fixture", Domain = "LAB-B" };
        Assert.Throws<ArgumentException>(() => options.Credential());
    }
}

using Remote.Core;

var options = new ConnectionOptions
{
    Host = "127.0.0.1", Port = int.Parse(args[0]), CertificateSha256 = args[1],
    User = @"FIXTURE\client", Password = "  Mock#09&中!  ", Audio = false,
    ConnectTimeout = TimeSpan.FromSeconds(10)
};
var trust = args[2] == "decline" ? null : new CertificateTrust(LegacyCredSspSha256: args[1]);
await using var session = RemoteSession.Create(options, trust);
try { await session.RunAsync(); }
catch (LegacyCredSspException) when (args[2] == "decline") { return 0; }
catch (System.Security.Authentication.AuthenticationException ex) when (args[2] == "bad-proof" && ex.Message.Contains("公钥绑定验证失败")) { return 0; }
catch (UnauthorizedAccessException ex) when (args[2] == "accept" && ex.Message.Contains("0x00000005")) { return 0; }
return 1;

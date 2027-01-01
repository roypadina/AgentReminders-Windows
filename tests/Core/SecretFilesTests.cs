using System.Security.Cryptography;

namespace AgentReminders.Tests;

public sealed class SecretFilesTests
{
    private sealed class Turned : ISecretWrap
    {
        public string Protect(string plain) => Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(new string([.. plain.Reverse()])));
        public string Unprotect(string stored)
        {
            try { return new string([.. System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(stored)).Reverse()]); }
            catch (FormatException) { throw new CryptographicException("damaged"); }
        }
    }

    [Fact]
    public void KeepsReplacesAndDeletes()
    {
        using var test = new TestFolder();
        var wrap = OperatingSystem.IsWindows() ? (ISecretWrap)new WindowsSecrets() : new Turned();
        var secrets = new SecretFiles(test["secrets"], wrap);
        Assert.Equal("", secrets.Get(NtfyConfig.TokenName));
        foreach (var value in new[] { "made-up token one", "שני" })
        {
            Assert.True(secrets.Set(NtfyConfig.TokenName, value));
            Assert.Equal(value, new SecretFiles(test["secrets"], wrap).Get(NtfyConfig.TokenName));
            Assert.DoesNotContain(value, test.Text("secrets", NtfyConfig.TokenName + ".bin"));
        }
        Assert.Equal("", secrets.Get(NtfyConfig.FallbackName));
        Assert.True(secrets.Set(NtfyConfig.TokenName, ""));
        Assert.False(test.Has("secrets", NtfyConfig.TokenName + ".bin"));
        Assert.True(secrets.Set(NtfyConfig.TokenName, ""));
    }

    [Fact]
    public void ADamagedOneIsNoEmptyOneAndNamesStayInTheFolder()
    {
        using var test = new TestFolder();
        var secrets = new SecretFiles(test["secrets"], OperatingSystem.IsWindows() ? new WindowsSecrets() : new Turned());
        test.Write("?", "secrets", NtfyConfig.TokenName + ".bin");
        Assert.Throws<CryptographicException>(() => secrets.Get(NtfyConfig.TokenName));
        foreach (var name in new[] { "", "../x", @"..\x", "a/b", "c:x" }) Assert.Throws<ArgumentException>(() => secrets.Set(name, "x"));
    }
}

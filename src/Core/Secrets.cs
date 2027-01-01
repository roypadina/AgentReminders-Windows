using System.Text.RegularExpressions;

namespace AgentReminders;

/// <summary>Tokens and other secrets, by name. The Mac's keychain; on Windows files that only this Windows user can unwrap.</summary>
internal interface ISecretStore
{
    /// <summary>"" when there is none. Throws when there is one that cannot be read: that is no reason to write a new one over it.</summary>
    string Get(string name);
    /// <summary>An empty value deletes it. False when it could not be stored.</summary>
    bool Set(string name, string value);
}

internal interface ISecretWrap
{
    string Protect(string plain);
    string Unprotect(string stored);
}

/// <summary>One file per secret, `secrets\&lt;name&gt;.bin`, wrapped for this Windows user. Shared by the app and the command line; a write replaces the whole file.</summary>
internal sealed partial class SecretFiles(string folder, ISecretWrap wrap) : ISecretStore
{
    /// <summary>The app's own. Only on Windows: elsewhere a test brings its own store.</summary>
    internal static ISecretStore Default => OperatingSystem.IsWindows() ? new SecretFiles(Path.Combine(AppHome.Folder, "secrets"), new WindowsSecrets())
        : throw new PlatformNotSupportedException("secrets are kept on Windows only; tests use MemorySecrets");

    public string Get(string name) => Files.Read(PathOf(name)) is { } data ? wrap.Unprotect(System.Text.Encoding.ASCII.GetString(data)) : "";

    public bool Set(string name, string value)
    {
        var path = PathOf(name);
        try
        {
            if (value.Length == 0) return Files.Delete(path);
            Files.Write(path, System.Text.Encoding.ASCII.GetBytes(wrap.Protect(value)));
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        {
            EventLog.Error("secrets", $"could not store {name}: {e.GetType().Name}");
            return false;
        }
    }

    /// <summary>The names are ours; anything else must not reach another folder.</summary>
    private string PathOf(string name) => NameForm().IsMatch(name) ? Path.Combine(folder, name + ".bin") : throw new ArgumentException("not a name of a secret", nameof(name));

    [GeneratedRegex(@"\A[A-Za-z0-9][A-Za-z0-9.-]{0,199}\z", RegexOptions.CultureInvariant)]
    private static partial Regex NameForm();
}

/// <summary>The server and value travel together inside the encrypted secret. Old files contain just the value.</summary>
internal sealed record PhoneSecret(string Server, string Value)
{
    private const string Prefix = "AgentReminders:phone-server-v1\n";

    internal static bool IsPacked(string text) => text.StartsWith(Prefix, StringComparison.Ordinal);

    internal string Pack() => Value.Length == 0 ? "" : Prefix + Json.Write(Json.Object(("server", Server), ("value", Value)), JsonStyle.Compact);

    internal static PhoneSecret? Unpack(string text, string legacyServer)
    {
        if (text.Length == 0) return null;
        if (!IsPacked(text)) return new(legacyServer, text);
        var packed = Json.TryParse(System.Text.Encoding.UTF8.GetBytes(text[Prefix.Length..]));
        return Json.AsText(packed.At("server")) is { Length: > 0 } server && Json.AsText(packed.At("value")) is { Length: > 0 } value
            ? new(server, value) : null;
    }

    public override string ToString() => nameof(PhoneSecret);
}

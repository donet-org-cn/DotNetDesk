using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Remote.Host;

internal delegate bool CheckPassword(ReadOnlySpan<byte> utf16);

internal sealed record SavedPassword(byte[] Salt, byte[] Hash, int Iterations = 600_000)
{
    internal const int MaxChars = 64;
    private const int CurrentIterations = 600_000;
    internal bool Valid => Salt is { Length: 16 } && Hash is { Length: 32 } && Iterations is >= 100_000 and <= 2_000_000;

    internal static SavedPassword Create(string value)
    {
        if (value.Length is 0 or > MaxChars || value.Any(char.IsControl))
            throw new ArgumentException("固定密码需为 1–64 个字符，且不能包含换行或控制字符。");
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] bytes = Encoding.Unicode.GetBytes(value);
        try { return new(salt, Rfc2898DeriveBytes.Pbkdf2(bytes, salt, CurrentIterations, HashAlgorithmName.SHA256, 32), CurrentIterations); }
        finally { CryptographicOperations.ZeroMemory(bytes); }
    }

    internal bool Matches(ReadOnlySpan<byte> value)
    {
        if (value.Length is 0 or > MaxChars * 2 || (value.Length & 1) != 0) return false;
        Span<byte> actual = stackalloc byte[32];
        try
        {
            Rfc2898DeriveBytes.Pbkdf2(value, Salt, actual, Iterations, HashAlgorithmName.SHA256);
            return CryptographicOperations.FixedTimeEquals(actual, Hash);
        }
        finally { CryptographicOperations.ZeroMemory(actual); }
    }
}

internal sealed record HostSettings
{
    internal const int ConnectionLimit = 16;
    public string Address { get; init; } = "127.0.0.1";
    public int Port { get; init; } = 3390;
    public int MaxConnections { get; init; } = 4;
    public bool UseFixedPassword { get; init; }
    public bool AutoAccept { get; init; }
    public bool AutoConsoleHandoff { get; init; }
    public SavedPassword? Password { get; init; }

    internal static string LocalPath()
    {
        string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (OperatingSystem.IsLinux())
        {
            string? xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            root = xdg != null && Path.IsPathFullyQualified(xdg) ? xdg :
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".local", "share");
        }
        if (!Path.IsPathFullyQualified(root)) throw new IOException("找不到当前用户的应用数据目录。");
        return Path.Combine(root, "RemoteDesk", "Host", "settings.json");
    }

    private HostSettings Validate()
    {
        if (!System.Net.IPAddress.TryParse(Address, out _) || Port is < 1 or > 65535 ||
            MaxConnections is < 1 or > ConnectionLimit || Password is { Valid: false } || (UseFixedPassword && Password == null))
            throw new InvalidDataException("被控端设置无效，请重新保存。");
        return this;
    }

    internal static HostSettings Load(string path)
    {
        try { return (JsonSerializer.Deserialize<HostSettings>(File.ReadAllBytes(path)) ?? throw new InvalidDataException()).Validate(); }
        catch (FileNotFoundException) { return new(); }
        catch (DirectoryNotFoundException) { return new(); }
    }

    internal void Save(string path)
    {
        Validate();
        WritePrivate(path, JsonSerializer.SerializeToUtf8Bytes(this));
    }

    internal static void WritePrivate(string path, ReadOnlySpan<byte> bytes)
    {
        string parent = Path.GetDirectoryName(path)!;
        if (OperatingSystem.IsLinux()) Directory.CreateDirectory(parent, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        else Directory.CreateDirectory(parent);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (OperatingSystem.IsLinux()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var file = new FileStream(temporary, options)) { file.Write(bytes); file.Flush(true); }
            File.Move(temporary, path, true);
        }
        finally { File.Delete(temporary); }
    }
}

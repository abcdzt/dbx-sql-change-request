using System.Security.Cryptography;
using System.Text;

namespace SqlChangeRequest;

/// <summary>PBKDF2 口令散列（审核库只存散列，插件内不保存明文口令）。</summary>
public static class Password
{
    const int Iterations = 60000;

    public static string Hash(string password)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        byte[] key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, Iterations, HashAlgorithmName.SHA256, 32);
        return $"pbkdf2${Iterations}${Convert.ToBase64String(salt)}${Convert.ToBase64String(key)}";
    }

    public static bool Verify(string password, string stored)
    {
        try
        {
            var parts = stored.Split('$');
            if (parts.Length != 4 || parts[0] != "pbkdf2") return false;
            int iter = int.Parse(parts[1]);
            byte[] salt = Convert.FromBase64String(parts[2]);
            byte[] expect = Convert.FromBase64String(parts[3]);
            byte[] key = Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(password), salt, iter, HashAlgorithmName.SHA256, expect.Length);
            return CryptographicOperations.FixedTimeEquals(key, expect);
        }
        catch { return false; }
    }
}

public sealed class Session
{
    public string Token = "";
    public UserDto User = new();
    public DateTime ExpiresAt;
    public string Host = "";
}

/// <summary>内存会话（不落盘；sidecar 重启后需要重新登录）。</summary>
public sealed class SessionTable
{
    readonly Dictionary<string, Session> _sessions = new(StringComparer.Ordinal);
    static readonly TimeSpan Ttl = TimeSpan.FromHours(12);

    public Session Create(UserDto user, string host)
    {
        var s = new Session
        {
            Token = Guid.NewGuid().ToString("N"),
            User = user,
            ExpiresAt = DateTime.Now.Add(Ttl),
            Host = host,
        };
        _sessions[s.Token] = s;
        return s;
    }

    public Session? Get(string token)
    {
        if (string.IsNullOrWhiteSpace(token)) return null;
        if (!_sessions.TryGetValue(token, out var s)) return null;
        if (s.ExpiresAt < DateTime.Now) { _sessions.Remove(token); return null; }
        return s;
    }

    public void Drop(string token) => _sessions.Remove(token ?? "");
}

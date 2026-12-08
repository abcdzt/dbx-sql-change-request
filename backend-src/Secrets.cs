using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SqlChangeRequest;

/// <summary>
/// 审核库口令的本机加密存放（Windows DPAPI，仅当前用户可解）。
/// 用 P/Invoke 直接调 crypt32，避免为了一个包再引 NuGet 依赖。
/// 加密失败时退化为可识别的明文标记（并在日志里提示），界面照常可用。
/// </summary>
public static class Secrets
{
    [StructLayout(LayoutKind.Sequential)]
    struct DATA_BLOB { public int cbData; public IntPtr pbData; }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptProtectData(ref DATA_BLOB pDataIn, string? szDataDescr, IntPtr pOptionalEntropy,
                                        IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern bool CryptUnprotectData(ref DATA_BLOB pDataIn, IntPtr ppszDataDescr, IntPtr pOptionalEntropy,
                                          IntPtr pvReserved, IntPtr pPromptStruct, int dwFlags, out DATA_BLOB pDataOut);

    const int CRYPTPROTECT_UI_FORBIDDEN = 0x1;

    public static string Protect(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        try
        {
            byte[] data = Encoding.UTF8.GetBytes(plain);
            var inBlob = new DATA_BLOB { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
            Marshal.Copy(data, 0, inBlob.pbData, data.Length);
            try
            {
                if (CryptProtectData(ref inBlob, "sql-change-request", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var outBlob))
                {
                    try
                    {
                        var buf = new byte[outBlob.cbData];
                        Marshal.Copy(outBlob.pbData, buf, 0, outBlob.cbData);
                        return "dpapi:" + Convert.ToBase64String(buf);
                    }
                    finally { LocalFree(outBlob.pbData); }
                }
            }
            finally { Marshal.FreeHGlobal(inBlob.pbData); }
        }
        catch (Exception ex) { Console.Error.WriteLine("[secret] protect failed: " + ex.Message); }
        return "plain:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(plain));
    }

    public static string Unprotect(string stored)
    {
        if (string.IsNullOrEmpty(stored)) return "";
        try
        {
            if (stored.StartsWith("plain:", StringComparison.Ordinal))
                return Encoding.UTF8.GetString(Convert.FromBase64String(stored.Substring(6)));
            if (!stored.StartsWith("dpapi:", StringComparison.Ordinal)) return "";
            byte[] data = Convert.FromBase64String(stored.Substring(6));
            var inBlob = new DATA_BLOB { cbData = data.Length, pbData = Marshal.AllocHGlobal(data.Length) };
            Marshal.Copy(data, 0, inBlob.pbData, data.Length);
            try
            {
                if (CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, CRYPTPROTECT_UI_FORBIDDEN, out var outBlob))
                {
                    try
                    {
                        var buf = new byte[outBlob.cbData];
                        Marshal.Copy(outBlob.pbData, buf, 0, outBlob.cbData);
                        return Encoding.UTF8.GetString(buf);
                    }
                    finally { LocalFree(outBlob.pbData); }
                }
            }
            finally { Marshal.FreeHGlobal(inBlob.pbData); }
        }
        catch (Exception ex) { Console.Error.WriteLine("[secret] unprotect failed: " + ex.Message); }
        return "";
    }

    /// <summary>共享口令的加解密：用于「把库口令存进环境配置以便跨机执行」。
    /// 用固定派生密钥做 AES-GCM —— 这是**混淆而非真正的密钥隔离**：能读到审核库的人仍可解出口令，
    /// 换来的好处是任何一台机器拿到环境信息就能执行（不必本机配 DBX 连接）。界面上已明确提示该权衡。</summary>
    public static string ProtectShared(string plain)
    {
        if (string.IsNullOrEmpty(plain)) return "";
        try
        {
            byte[] key = SharedKey();
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] data = Encoding.UTF8.GetBytes(plain);
            byte[] tag = new byte[16];
            byte[] cipher = new byte[data.Length];
            using var gcm = new System.Security.Cryptography.AesGcm(key, 16);
            gcm.Encrypt(nonce, data, cipher, tag);
            return "aesgcm:" + Convert.ToBase64String(nonce.Concat(tag).Concat(cipher).ToArray());
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[secret] ProtectShared failed: " + ex.Message);
            return "";
        }
    }

    public static string UnprotectShared(string stored)
    {
        if (string.IsNullOrEmpty(stored) || !stored.StartsWith("aesgcm:", StringComparison.Ordinal)) return "";
        try
        {
            byte[] all = Convert.FromBase64String(stored.Substring(7));
            if (all.Length < 29) return "";
            byte[] nonce = all.Take(12).ToArray();
            byte[] tag = all.Skip(12).Take(16).ToArray();
            byte[] cipher = all.Skip(28).ToArray();
            byte[] plain = new byte[cipher.Length];
            using var gcm = new System.Security.Cryptography.AesGcm(SharedKey(), 16);
            gcm.Decrypt(nonce, cipher, tag, plain);
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[secret] UnprotectShared failed: " + ex.Message);
            return "";
        }
    }

    /* ================= 审核库连接串（给同事导入用） ================= */

    /// <summary>连接串前缀，便于识别与将来换格式。</summary>
    public const string BundlePrefix = "SCR1:";

    /// <summary>
    /// 导出/导入用的加密（AES-GCM + 固定派生密钥）：跨机器可解，**属于混淆而非密钥隔离**——
    /// 谁拿到这个串、又装了本插件，就能解出里面的审核库口令。所以界面必须如实提示，
    /// 并建议用一个只对 scr_* 表有权限的专用账号。
    /// </summary>
    public static string ProtectBundle(string plain)
    {
        try
        {
            byte[] key = BundleKey();
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] data = Encoding.UTF8.GetBytes(plain);
            byte[] tag = new byte[16];
            byte[] cipher = new byte[data.Length];
            using var gcm = new AesGcm(key, 16);
            gcm.Encrypt(nonce, data, cipher, tag, Encoding.UTF8.GetBytes(BundlePrefix));
            return BundlePrefix + Convert.ToBase64String(nonce.Concat(tag).Concat(cipher).ToArray())
                .Replace('+', '-').Replace('/', '_').TrimEnd('=');
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[bundle] protect failed: " + ex.Message);
            return "";
        }
    }

    public static string UnprotectBundle(string bundle)
    {
        if (string.IsNullOrWhiteSpace(bundle)) return "";
        string t = bundle.Trim().Replace(" ", "").Replace("\r", "").Replace("\n", "");
        if (!t.StartsWith(BundlePrefix, StringComparison.Ordinal)) return "";
        try
        {
            string b64 = t.Substring(BundlePrefix.Length).Replace('-', '+').Replace('_', '/');
            switch (b64.Length % 4) { case 2: b64 += "=="; break; case 3: b64 += "="; break; }
            byte[] all = Convert.FromBase64String(b64);
            if (all.Length < 29) return "";
            byte[] nonce = all.Take(12).ToArray();
            byte[] tag = all.Skip(12).Take(16).ToArray();
            byte[] cipher = all.Skip(28).ToArray();
            byte[] plain = new byte[cipher.Length];
            using var gcm = new AesGcm(BundleKey(), 16);
            gcm.Decrypt(nonce, cipher, tag, plain, Encoding.UTF8.GetBytes(BundlePrefix));
            return Encoding.UTF8.GetString(plain);
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("[bundle] unprotect failed: " + ex.Message);
            return "";
        }
    }

    /// <summary>连接串专用派生密钥（与共享口令分开，避免同一把钥匙）。</summary>
    static byte[] BundleKey()
        => Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes("zhanght.database-change|audit-store-bundle"),
            Encoding.UTF8.GetBytes("scr-bundle-salt-v1"), 50000, HashAlgorithmName.SHA256, 32);

    /// <summary>固定派生密钥（跨机器一致，故只是混淆）。</summary>
    static byte[] SharedKey()
        => Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes("zhanght.database-change|shared-db-credential"),
            Encoding.UTF8.GetBytes("scr-shared-salt-v1"), 50000, HashAlgorithmName.SHA256, 32);

    [DllImport("kernel32.dll")]
    static extern IntPtr LocalFree(IntPtr hMem);
}

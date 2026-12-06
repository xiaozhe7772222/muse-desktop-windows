using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace MuseDesktop;

/// <summary>
/// Holds captured official Muse OAuth credentials (ABRA token) in memory and
/// persists an optional DPAPI-protected per-user cache under LocalAppData.
/// Plaintext credentials are never logged or written to settings.json.
/// </summary>
public sealed class SessionTokenVault
{
    private readonly object _lock = new();
    private readonly string _dataDir;
    private string? _abraToken;
    private HatchVmLease? _directLease;
    private string? _activeProfile;

    public event Action<string>? TokenCaptured;
    public event Action<HatchVmLease>? LeaseCaptured;

    public SessionTokenVault(string dataDir)
    {
        _dataDir = dataDir;
    }

    public bool HasAbraToken
    {
        get { lock (_lock) return !string.IsNullOrEmpty(_abraToken); }
    }

    public bool HasDirectLease
    {
        get { lock (_lock) return _directLease is not null; }
    }

    public bool HasAnyCredentials
    {
        get { lock (_lock) return !string.IsNullOrEmpty(_abraToken) || _directLease is not null; }
    }

    public string DirectLeaseSummary
    {
        get
        {
            lock (_lock)
            {
                if (_directLease is null) return "";
                string fp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_directLease.VmAuthToken)))[..8].ToLowerInvariant();
                return $"{_directLease.VmName} ({fp})";
            }
        }
    }

    public HatchVmLease? GetDirectLease()
    {
        lock (_lock) return _directLease;
    }

    public string AbraTokenFingerprint
    {
        get
        {
            lock (_lock)
            {
                if (string.IsNullOrEmpty(_abraToken)) return "";
                return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(_abraToken)))[..8].ToLowerInvariant();
            }
        }
    }

    public string? GetAbraToken()
    {
        lock (_lock) return _abraToken;
    }

    public static bool IsValidAbraToken(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        if (!value.StartsWith("ABRA", StringComparison.Ordinal)) return false;
        if (value.Length is < 20 or > 4096) return false;
        foreach (char c in value)
        {
            if (c < 33 || c > 126) return false;
        }
        return true;
    }

    public bool TryCaptureAuthorizationHeader(string? headerValue, string profileName)
    {
        if (string.IsNullOrWhiteSpace(headerValue)) return false;
        const string prefix = "Bearer ";
        if (!headerValue.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return false;
        string candidate = headerValue[prefix.Length..].Trim();
        if (!IsValidAbraToken(candidate)) return false;

        bool changed;
        lock (_lock)
        {
            changed = !string.Equals(_abraToken, candidate, StringComparison.Ordinal) ||
                      !string.Equals(_activeProfile, profileName, StringComparison.OrdinalIgnoreCase);
            _abraToken = candidate;
            _activeProfile = profileName;
        }

        if (changed)
        {
            SaveEncryptedToken(profileName, candidate);
            TokenCaptured?.Invoke(AbraTokenFingerprint);
        }
        return true;
    }

    public bool TryCaptureNoiseWebSocketUrl(string? url, string profileName)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (!uri.Host.EndsWith("hatch.metaaivm.com", StringComparison.OrdinalIgnoreCase)) return false;
        if (!uri.AbsolutePath.Contains("/v1/noise", StringComparison.OrdinalIgnoreCase)) return false;

        string? vmId = null;
        string? authToken = null;
        string q = uri.Query.TrimStart('?');
        foreach (string part in q.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string k = Uri.UnescapeDataString(part[..eq]);
            string v = Uri.UnescapeDataString(part[(eq + 1)..]);
            if (k == "vm_id") vmId = v;
            else if (k == "auth_token") authToken = v;
        }

        if (string.IsNullOrWhiteSpace(vmId) || string.IsNullOrWhiteSpace(authToken) || authToken.Length < 10)
        {
            return false;
        }

        var candidate = new HatchVmLease(vmId.Trim(), authToken.Trim(), IsDefault: true, IsConfidential: false);
        bool changed;
        lock (_lock)
        {
            changed = _directLease is null ||
                      !string.Equals(_directLease.VmName, candidate.VmName, StringComparison.Ordinal) ||
                      !string.Equals(_directLease.VmAuthToken, candidate.VmAuthToken, StringComparison.Ordinal) ||
                      !string.Equals(_activeProfile, profileName, StringComparison.OrdinalIgnoreCase);
            _directLease = candidate;
            _activeProfile = profileName;
        }

        if (changed)
        {
            SaveEncryptedLease(profileName, candidate);
            LeaseCaptured?.Invoke(candidate);
        }
        return true;
    }

    public void LoadForProfile(string profileName)
    {
        string path = GetCachePath(profileName);
        string? restored = null;
        try
        {
            if (File.Exists(path))
            {
                byte[] cipher = File.ReadAllBytes(path);
                byte[] plain = DpapiUnprotect(cipher);
                string token = Encoding.UTF8.GetString(plain);
                if (IsValidAbraToken(token))
                {
                    restored = token;
                }
            }
        }
        catch { }

        HatchVmLease? restoredLease = LoadEncryptedLease(profileName);

        lock (_lock)
        {
            _activeProfile = profileName;
            _abraToken = restored;
            _directLease = restoredLease;
        }
    }

    private void SaveEncryptedToken(string profileName, string token)
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            byte[] plain = Encoding.UTF8.GetBytes(token);
            byte[] cipher = DpapiProtect(plain);
            File.WriteAllBytes(GetCachePath(profileName), cipher);
        }
        catch { }
    }

    private void SaveEncryptedLease(string profileName, HatchVmLease lease)
    {
        try
        {
            Directory.CreateDirectory(_dataDir);
            string json = System.Text.Json.JsonSerializer.Serialize(new { vm_name = lease.VmName, vm_auth_token = lease.VmAuthToken });
            byte[] cipher = DpapiProtect(Encoding.UTF8.GetBytes(json));
            File.WriteAllBytes(GetLeaseCachePath(profileName), cipher);
        }
        catch { }
    }

    private HatchVmLease? LoadEncryptedLease(string profileName)
    {
        try
        {
            string path = GetLeaseCachePath(profileName);
            if (!File.Exists(path)) return null;
            byte[] plain = DpapiUnprotect(File.ReadAllBytes(path));
            using var doc = System.Text.Json.JsonDocument.Parse(plain);
            string vm = doc.RootElement.TryGetProperty("vm_name", out var v) ? v.GetString() ?? "" : "";
            string tok = doc.RootElement.TryGetProperty("vm_auth_token", out var t) ? t.GetString() ?? "" : "";
            if (!string.IsNullOrWhiteSpace(vm) && !string.IsNullOrWhiteSpace(tok))
            {
                return new HatchVmLease(vm, tok, IsDefault: true, IsConfidential: false);
            }
        }
        catch { }
        return null;
    }

    private string GetCachePath(string profileName)
    {
        return Path.Combine(_dataDir, $"session-cache-{SanitizeProfileName(profileName)}.bin");
    }

    private string GetLeaseCachePath(string profileName)
    {
        return Path.Combine(_dataDir, $"lease-cache-{SanitizeProfileName(profileName)}.bin");
    }

    private static string SanitizeProfileName(string profileName)
    {
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            profileName = profileName.Replace(c, '_');
        }
        return string.IsNullOrWhiteSpace(profileName) ? "Default" : profileName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DATA_BLOB
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptProtectData(
        ref DATA_BLOB pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern bool CryptUnprotectData(
        ref DATA_BLOB pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DATA_BLOB pDataOut);

    [DllImport("kernel32.dll")]
    private static extern IntPtr LocalFree(IntPtr hMem);

    internal static byte[] DpapiProtect(byte[] plainBytes)
    {
        var inBlob = new DATA_BLOB
        {
            cbData = plainBytes.Length,
            pbData = Marshal.AllocHGlobal(plainBytes.Length),
        };
        try
        {
            Marshal.Copy(plainBytes, 0, inBlob.pbData, plainBytes.Length);
            if (!CryptProtectData(ref inBlob, "MuseDesktopToken", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
            {
                throw new InvalidOperationException("CryptProtectData failed: " + Marshal.GetLastWin32Error());
            }
            try
            {
                byte[] result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inBlob.pbData);
        }
    }

    internal static byte[] DpapiUnprotect(byte[] cipherBytes)
    {
        var inBlob = new DATA_BLOB
        {
            cbData = cipherBytes.Length,
            pbData = Marshal.AllocHGlobal(cipherBytes.Length),
        };
        try
        {
            Marshal.Copy(cipherBytes, 0, inBlob.pbData, cipherBytes.Length);
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out var outBlob))
            {
                throw new InvalidOperationException("CryptUnprotectData failed: " + Marshal.GetLastWin32Error());
            }
            try
            {
                byte[] result = new byte[outBlob.cbData];
                Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
                return result;
            }
            finally
            {
                if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(inBlob.pbData);
        }
    }
}

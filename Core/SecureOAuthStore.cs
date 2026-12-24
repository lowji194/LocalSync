using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;

namespace LocalSync.Core;

public static class SecureOAuthStore
{
    [StructLayout(LayoutKind.Sequential)]
    private struct DataBlob
    {
        public int cbData;
        public IntPtr pbData;
    }

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool CryptProtectData(
        ref DataBlob pDataIn,
        string? szDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("crypt32.dll", SetLastError = true, CharSet = CharSet.Auto)]
    private static extern bool CryptUnprotectData(
        ref DataBlob pDataIn,
        IntPtr ppszDataDescr,
        IntPtr pOptionalEntropy,
        IntPtr pvReserved,
        IntPtr pPromptStruct,
        int dwFlags,
        out DataBlob pDataOut);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr LocalFree(IntPtr hMem);

    private sealed class StoredPair
    {
        public string ClientId { get; set; } = "";
        public string ClientSecret { get; set; } = "";
    }

    private static string GetStorePath(string dataDir) => Path.Combine(dataDir, "google-oauth.dat");

    public static bool HasSavedCredentials(string dataDir)
    {
        var path = GetStorePath(dataDir);
        return File.Exists(path) && new FileInfo(path).Length > 0;
    }

    public static void SaveCredentials(string dataDir, string clientId, string clientSecret)
    {
        var cid = (clientId ?? "").Trim();
        var sec = (clientSecret ?? "").Trim();
        if (string.IsNullOrEmpty(cid) || string.IsNullOrEmpty(sec))
        {
            throw new InvalidOperationException("Vui lòng nhập đầy đủ cả Client ID và Client Secret.");
        }

        var json = JsonSerializer.Serialize(new StoredPair { ClientId = cid, ClientSecret = sec });
        var rawBytes = Encoding.UTF8.GetBytes(json);
        var protectedBytes = ProtectBytes(rawBytes);
        Directory.CreateDirectory(dataDir);
        var path = GetStorePath(dataDir);
        var tmp = $"{path}.{Guid.NewGuid():N}.tmp";
        File.WriteAllBytes(tmp, protectedBytes);
        File.Move(tmp, path, overwrite: true);
    }

    public static (string clientId, string clientSecret)? LoadCredentials(string dataDir)
    {
        var path = GetStorePath(dataDir);
        if (!File.Exists(path)) return null;
        try
        {
            var protectedBytes = File.ReadAllBytes(path);
            var rawBytes = UnprotectBytes(protectedBytes);
            var json = Encoding.UTF8.GetString(rawBytes);
            var pair = JsonSerializer.Deserialize<StoredPair>(json);
            if (pair is null || string.IsNullOrWhiteSpace(pair.ClientId) || string.IsNullOrWhiteSpace(pair.ClientSecret))
            {
                return null;
            }
            return (pair.ClientId, pair.ClientSecret);
        }
        catch
        {
            return null;
        }
    }

    public static void ClearCredentials(string dataDir)
    {
        var path = GetStorePath(dataDir);
        if (File.Exists(path)) File.Delete(path);
    }

    private static byte[] ProtectBytes(byte[] plain)
    {
        var handle = GCHandle.Alloc(plain, GCHandleType.Pinned);
        DataBlob outBlob = default;
        try
        {
            var inBlob = new DataBlob { cbData = plain.Length, pbData = handle.AddrOfPinnedObject() };
            if (!CryptProtectData(ref inBlob, "LocalSync", IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out outBlob))
            {
                throw new InvalidOperationException("Không thể mã hóa thông tin xác thực trên Windows.");
            }
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            handle.Free();
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }

    private static byte[] UnprotectBytes(byte[] cipher)
    {
        var handle = GCHandle.Alloc(cipher, GCHandleType.Pinned);
        DataBlob outBlob = default;
        try
        {
            var inBlob = new DataBlob { cbData = cipher.Length, pbData = handle.AddrOfPinnedObject() };
            if (!CryptUnprotectData(ref inBlob, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 0, out outBlob))
            {
                throw new InvalidOperationException("Không thể giải mã thông tin xác thực.");
            }
            var result = new byte[outBlob.cbData];
            Marshal.Copy(outBlob.pbData, result, 0, outBlob.cbData);
            return result;
        }
        finally
        {
            handle.Free();
            if (outBlob.pbData != IntPtr.Zero) LocalFree(outBlob.pbData);
        }
    }
}

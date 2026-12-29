using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace TaiNgheVN.Core.Utilities;

/// <summary>
/// Sinh point id ổn định (UUIDv5, SHA-1) cho Qdrant để re-index/upsert không tạo bản trùng.
/// Cùng input luôn ra cùng id giữa các process và nền tảng.
/// </summary>
public static class VectorPointIds
{
    private const string NamespaceGuidText = "6f7b3c2e-9a4d-4d1e-8b2f-1c9d5e7a3b4f";
    private static readonly byte[] NamespaceBytes = ToNetworkOrder(Guid.Parse(NamespaceGuidText));

    public static Guid DeterministicUuidV5(string input)
    {
        ArgumentNullException.ThrowIfNull(input);

        var inputBytes = Encoding.UTF8.GetBytes(input);
        var hashInput = new byte[NamespaceBytes.Length + inputBytes.Length];
        Buffer.BlockCopy(NamespaceBytes, 0, hashInput, 0, NamespaceBytes.Length);
        Buffer.BlockCopy(inputBytes, 0, hashInput, NamespaceBytes.Length, inputBytes.Length);

        Span<byte> hash = stackalloc byte[20];
        SHA1.HashData(hashInput, hash);

        Span<byte> uuidBytes = stackalloc byte[16];
        hash[..16].CopyTo(uuidBytes);

        uuidBytes[6] = (byte)((uuidBytes[6] & 0x0F) | 0x50);
        uuidBytes[8] = (byte)((uuidBytes[8] & 0x3F) | 0x80);

        return new Guid(uuidBytes);
    }

    public static string ForProduct(int productId)
    {
        var key = string.Create(CultureInfo.InvariantCulture, $"product:{productId}");
        return DeterministicUuidV5(key).ToString("D");
    }

    public static string ForPolicyChunk(string slug, int index)
    {
        if (slug is null)
            throw new ArgumentNullException(nameof(slug));

        var trimmedSlug = slug.Trim();
        if (trimmedSlug.Length == 0)
            throw new ArgumentException("Slug chính sách không được để trống.", nameof(slug));
        if (index < 0)
            throw new ArgumentOutOfRangeException(nameof(index), index, "Chỉ số chunk phải lớn hơn hoặc bằng 0.");

        var key = string.Create(CultureInfo.InvariantCulture, $"policy:{trimmedSlug}:chunk:{index}");
        return DeterministicUuidV5(key).ToString("D");
    }

    private static byte[] ToNetworkOrder(Guid guid)
    {
        var bytes = guid.ToByteArray();
        Array.Reverse(bytes, 0, 4);
        Array.Reverse(bytes, 4, 2);
        Array.Reverse(bytes, 6, 2);
        return bytes;
    }
}

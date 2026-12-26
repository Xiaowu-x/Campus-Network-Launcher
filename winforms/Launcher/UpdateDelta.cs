using System.IO.Compression;
using System.Security.Cryptography;

namespace Campus;

// 只处理已通过 GitHub 附件摘要校验的补丁。在交接目录生成新文件，不原位修改旧 EXE。
internal static class UpdateDelta
{
    internal static void Restore(Stream patch, string original, string output, CancellationToken ct)
    {
        using var decoded = new GZipStream(patch, CompressionMode.Decompress, true);
        using var reader = new BinaryReader(decoded);
        if (!reader.ReadBytes(4).AsSpan().SequenceEqual("CNL1"u8)) throw new InvalidDataException("不支持此增量格式。");
        using var source = File.OpenRead(original);
        if (!reader.ReadBytes(32).AsSpan().SequenceEqual(SHA256.HashData(source)))
            throw new InvalidDataException("本机程序与补丁起始版本不匹配。");
        var expected = reader.ReadBytes(32);
        int size = reader.ReadInt32();
        if (size <= 0 || size > Updates.Limit) throw new InvalidDataException("增量目标大小无效。");
        using var dest = new FileStream(output, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
        byte[] buffer = new byte[81920];
        int count = 0;
        while (dest.Position < size)
        {
            ct.ThrowIfCancellationRequested();
            int offset = reader.ReadInt32(), length = reader.ReadInt32();
            if (offset < -1 || length <= 0 || length > size - dest.Position ||
                offset >= 0 && offset > source.Length - length || ++count > 262144)
                throw new InvalidDataException("增量数据范围无效。");
            Stream input = decoded;
            if (offset >= 0) { source.Position = offset; input = source; }
            while (length > 0)
            {
                ct.ThrowIfCancellationRequested();
                int n = Math.Min(length, buffer.Length);
                input.ReadExactly(buffer, 0, n);
                dest.Write(buffer, 0, n);
                length -= n;
            }
        }
        dest.Flush(true);
        dest.Position = 0;
        if (decoded.ReadByte() != -1 || !SHA256.HashData(dest).AsSpan().SequenceEqual(expected))
            throw new InvalidDataException("增量还原后的程序校验失败。");
    }
}

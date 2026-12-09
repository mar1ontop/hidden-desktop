using System;
using System.IO;
using System.Text;

namespace Nf10.Desktop.Services;


internal static class BoundedFileReader
{
    public static bool TryReadUtf8Bytes(string path, int maxBytes, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrWhiteSpace(path) || maxBytes < 0)
        {
            return false;
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length < 0 || info.Length > maxBytes)
            {
                return false;
            }

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024,
                FileOptions.SequentialScan);
            if (stream.Length < 0 || stream.Length > maxBytes || stream.Length > int.MaxValue)
            {
                return false;
            }

            var length = checked((int)stream.Length);
            bytes = new byte[length];
            var offset = 0;
            while (offset < bytes.Length)
            {
                var read = stream.Read(bytes, offset, bytes.Length - offset);
                if (read <= 0)
                {
                    bytes = [];
                    return false;
                }

                offset += read;
            }


            if (stream.Length > maxBytes || stream.Position != stream.Length)
            {
                bytes = [];
                return false;
            }

            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException or OverflowException)
        {
            bytes = [];
            return false;
        }
    }

    public static bool TryReadUtf8Text(string path, int maxBytes, out string text)
    {
        text = string.Empty;
        if (string.IsNullOrWhiteSpace(path) || maxBytes < 0)
        {
            return false;
        }

        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length > maxBytes)
            {
                return false;
            }

            using var stream = new FileStream(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                bufferSize: 64 * 1024,
                FileOptions.SequentialScan);
            if (stream.Length > maxBytes)
            {
                return false;
            }

            using var reader = new StreamReader(
                stream,
                Encoding.UTF8,
                detectEncodingFromByteOrderMarks: true,
                bufferSize: 16 * 1024,
                leaveOpen: false);
            var builder = new StringBuilder(Math.Min(maxBytes, 16 * 1024));
            var buffer = new char[16 * 1024];
            var totalUtf8Bytes = 0;

            while (true)
            {
                var read = reader.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                totalUtf8Bytes += Encoding.UTF8.GetByteCount(buffer, 0, read);
                if (totalUtf8Bytes > maxBytes)
                {
                    text = string.Empty;
                    return false;
                }

                builder.Append(buffer, 0, read);
            }

            text = builder.ToString();
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            return false;
        }
    }
}

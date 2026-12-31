using System.Text;

namespace MOSMOS.Tools;

/// <summary>A text file decoded with its original encoding and byte-order-mark state.</summary>
public sealed record DecodedTextFile(string Text, Encoding Encoding, bool HasBom);

/// <summary>
/// Encoding detection and preservation for text files. Supported encodings: UTF-8 (with or without BOM), UTF-16 LE/BE
/// with BOM. Binary and undecodable files are rejected rather than corrupted.
/// </summary>
public static class TextFileCodec
{
    public const int MaximumTextBytes = 1_048_576;

    private static readonly UTF8Encoding StrictUtf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: true);
    private static readonly byte[] Utf8Preamble = [0xEF, 0xBB, 0xBF];

    /// <summary>True when the payload contains a NUL byte in the first 4 KB (same heuristic as the read tools).</summary>
    public static bool LooksBinary(ReadOnlySpan<byte> bytes)
    {
        var sample = bytes.Length > 4096 ? bytes[..4096] : bytes;
        return sample.IndexOf((byte)0) >= 0;
    }

    public static DecodedTextFile Decode(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);

        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            try
            {
                var text = StrictUtf8.GetString(bytes, 3, bytes.Length - 3);
                return new DecodedTextFile(text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), HasBom: true);
            }
            catch (DecoderFallbackException ex)
            {
                throw new NotSupportedException($"The file has a UTF-8 byte-order mark but is not valid UTF-8: {ex.Message}");
            }
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
        {
            return new DecodedTextFile(Encoding.Unicode.GetString(bytes, 2, bytes.Length - 2), Encoding.Unicode, HasBom: true);
        }

        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
        {
            return new DecodedTextFile(Encoding.BigEndianUnicode.GetString(bytes, 2, bytes.Length - 2), Encoding.BigEndianUnicode, HasBom: true);
        }

        if (LooksBinary(bytes))
        {
            throw new NotSupportedException("The file appears to be binary and cannot be edited as text.");
        }

        try
        {
            var text = StrictUtf8.GetString(bytes);
            return new DecodedTextFile(text, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), HasBom: false);
        }
        catch (DecoderFallbackException ex)
        {
            throw new NotSupportedException($"The file is not valid UTF-8 text and its encoding cannot be preserved: {ex.Message}");
        }
    }

    public static string EncodingDisplayName(Encoding encoding)
    {
        if (encoding is UTF8Encoding)
        {
            return "UTF-8";
        }

        if (ReferenceEquals(encoding, Encoding.Unicode))
        {
            return "UTF-16 LE";
        }

        if (ReferenceEquals(encoding, Encoding.BigEndianUnicode))
        {
            return "UTF-16 BE";
        }

        return encoding.WebName;
    }

    public static byte[] Encode(string text, Encoding encoding, bool hasBom)
    {
        var body = encoding.GetBytes(text);
        if (!hasBom)
        {
            return body;
        }

        var preamble = encoding is UTF8Encoding ? Utf8Preamble : encoding.GetPreamble();
        if (preamble.Length == 0)
        {
            return body;
        }

        var result = new byte[preamble.Length + body.Length];
        Buffer.BlockCopy(preamble, 0, result, 0, preamble.Length);
        Buffer.BlockCopy(body, 0, result, preamble.Length, body.Length);
        return result;
    }

    /// <summary>Splits text into lines the same way <see cref="File.ReadAllLines(string)"/> does.</summary>
    public static string[] SplitLines(string text)
    {
        if (text.Length == 0)
        {
            return [];
        }

        var lines = new List<string>();
        using var reader = new StringReader(text);
        while (reader.ReadLine() is { } line)
        {
            lines.Add(line);
        }

        return lines.ToArray();
    }

    /// <summary>True when the text predominantly uses CRLF line endings.</summary>
    public static bool UsesCrLf(string text)
    {
        var crlf = 0;
        var loneLf = 0;
        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] != '\n')
            {
                continue;
            }

            if (index > 0 && text[index - 1] == '\r')
            {
                crlf++;
            }
            else
            {
                loneLf++;
            }
        }

        return crlf > 0 && crlf >= loneLf;
    }

    /// <summary>Converts line endings of <paramref name="content"/> to CRLF when the existing file uses CRLF.</summary>
    public static string MatchLineEndings(string content, string originalText)
    {
        if (!UsesCrLf(originalText))
        {
            return content;
        }

        return ConvertLineEndings(content, crlf: true);
    }

    /// <summary>Normalizes all line endings in <paramref name="content"/> to CRLF or LF.</summary>
    public static string ConvertLineEndings(string content, bool crlf)
    {
        var builder = new StringBuilder(content.Length + 16);
        for (var index = 0; index < content.Length; index++)
        {
            var character = content[index];
            if (character == '\r')
            {
                if (index + 1 < content.Length && content[index + 1] == '\n')
                {
                    index++;
                }

                builder.Append(crlf ? "\r\n" : "\n");
            }
            else if (character == '\n')
            {
                builder.Append(crlf ? "\r\n" : "\n");
            }
            else
            {
                builder.Append(character);
            }
        }

        return builder.ToString();
    }
}

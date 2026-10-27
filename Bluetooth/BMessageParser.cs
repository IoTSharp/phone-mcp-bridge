using System.Globalization;
using System.Text;

namespace DarkHoney.PhoneMcpBridge.Bluetooth;

internal static class BMessageParser
{
    private static readonly UTF8Encoding StrictUtf8 = new(false, true);

    internal static BMessageParseResult ParseSms(byte[] bytes)
    {
        if (bytes.Length is 0 or > MapClient.MaximumMessageBytes) return Fail("bmessage_size_invalid");
        try
        {
            var text = StrictUtf8.GetString(bytes);
            if (text.Any(character => character == '\0' || char.IsControl(character) && character is not ('\r' or '\n' or '\t')))
                return Fail("bmessage_nontext");
            if (text.Replace("\r\n", string.Empty, StringComparison.Ordinal).IndexOfAny(['\r', '\n']) >= 0)
                return Fail("bmessage_line_endings_invalid");
            var reader = new FrameReader(bytes);
            reader.Expect("BEGIN:BMSG");
            reader.Expect("VERSION:1.0");
            var status = reader.Line();
            if (status is not ("STATUS:READ" or "STATUS:UNREAD")) return Fail("bmessage_status_invalid");
            var type = reader.Line();
            if (type is not ("TYPE:SMS_GSM" or "TYPE:SMS_CDMA")) return Fail("bmessage_type_not_sms");
            if (!reader.Line().Equals("FOLDER:telecom/msg/inbox", StringComparison.OrdinalIgnoreCase))
                return Fail("bmessage_folder_not_inbox");
            if (reader.Peek() == "BEGIN:VCARD") ReadVCard(reader);
            reader.Expect("BEGIN:BENV");
            var recipients = 0;
            while (reader.Peek() == "BEGIN:VCARD")
            {
                if (++recipients > 16) return Fail("bmessage_recipient_limit");
                ReadVCard(reader);
            }
            reader.Expect("BEGIN:BBODY");
            // UTF-8 SMS has exactly one text object and no ENCODING or PARTID
            // property (SIG MAP 1.4.2 section 3.1.3). Native SMS PDU is rejected.
            reader.Expect("CHARSET:UTF-8");
            if (reader.Peek().StartsWith("LANGUAGE:", StringComparison.Ordinal))
            {
                var language = reader.Line()[9..];
                if (language.Length is 0 or > 32 || !language.All(character => char.IsAsciiLetter(character) || character == '-'))
                    return Fail("bmessage_language_invalid");
            }
            var lengthLine = reader.Line();
            if (!lengthLine.StartsWith("LENGTH:", StringComparison.Ordinal) ||
                !int.TryParse(lengthLine.AsSpan(7), NumberStyles.None, CultureInfo.InvariantCulture, out var length) ||
                length is < 22 or > MapClient.MaximumMessageBytes)
                return Fail("bmessage_length_invalid");
            var content = reader.Bytes(length);
            ReadOnlySpan<byte> prefix = "BEGIN:MSG\r\n"u8;
            ReadOnlySpan<byte> suffix = "\r\nEND:MSG\r\n"u8;
            if (!content.StartsWith(prefix) || !content.EndsWith(suffix)) return Fail("bmessage_length_or_frame_mismatch");
            var body = StrictUtf8.GetString(content[prefix.Length..^suffix.Length]);
            var lines = body.Split("\r\n", StringSplitOptions.None);
            for (var index = 0; index < lines.Length; index++)
            {
                var line = lines[index];
                if (line.StartsWith("END:MSG", StringComparison.Ordinal) ||
                    line is "BEGIN:MSG" or "BEGIN:BMSG" or "END:BMSG" or "BEGIN:BENV" or "END:BENV" or "BEGIN:BBODY" or "END:BBODY")
                    return Fail("bmessage_nested_or_ambiguous");
                var unescaped = line.TrimStart('/');
                if (line.StartsWith('/') && unescaped.StartsWith("END:MSG", StringComparison.Ordinal))
                    lines[index] = line[1..];
            }
            if (reader.Peek() == string.Empty) reader.Line();
            reader.Expect("END:BBODY");
            reader.Expect("END:BENV");
            reader.Expect("END:BMSG");
            if (!reader.End) return Fail("bmessage_trailing_data");
            return new(true, string.Join("\r\n", lines), type[5..], status == "STATUS:READ", null);
        }
        catch (DecoderFallbackException) { return Fail("bmessage_utf8_invalid"); }
        catch (FormatException) { return Fail("bmessage_frame_invalid"); }
        catch (ArgumentOutOfRangeException) { return Fail("bmessage_frame_invalid"); }
    }

    private static void ReadVCard(FrameReader reader)
    {
        reader.Expect("BEGIN:VCARD");
        var version = reader.Line();
        if (version is not ("VERSION:2.1" or "VERSION:3.0")) throw new FormatException();
        var hasName = false;
        var hasFormattedName = false;
        for (var count = 0; count < 64; count++)
        {
            var line = reader.Line();
            if (line == "END:VCARD")
            {
                if (!hasName || version == "VERSION:3.0" && !hasFormattedName) throw new FormatException();
                return;
            }
            var colon = line.IndexOf(':');
            if (colon <= 0) throw new FormatException();
            var key = line[..colon].Split(';')[0];
            if (key is not ("N" or "FN" or "TEL" or "EMAIL")) throw new FormatException();
            hasName |= key == "N";
            hasFormattedName |= key == "FN";
        }
        throw new FormatException();
    }

    private static BMessageParseResult Fail(string code) => new(false, null, null, false, code);

    private sealed class FrameReader(byte[] bytes)
    {
        private int _position;
        internal bool End => _position == bytes.Length;
        internal string Peek() { var saved = _position; var line = Line(); _position = saved; return line; }
        internal string Line()
        {
            var remaining = bytes.AsSpan(_position);
            var end = remaining.IndexOf("\r\n"u8);
            if (end < 0 || end > 4096) throw new FormatException();
            var line = StrictUtf8.GetString(remaining[..end]);
            _position += end + 2;
            return line;
        }
        internal void Expect(string expected) { if (Line() != expected) throw new FormatException(); }
        internal ReadOnlySpan<byte> Bytes(int length)
        {
            if (length > bytes.Length - _position) throw new FormatException();
            var result = bytes.AsSpan(_position, length);
            _position += length;
            return result;
        }
    }
}

internal sealed record BMessageParseResult(bool Succeeded, string? Body, string? Type, bool IsRead, string? ErrorCode);

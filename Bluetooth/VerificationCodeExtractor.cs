using System.Globalization;
using System.Text.RegularExpressions;

namespace DarkHoney.PhoneMcpBridge.Bluetooth;

internal sealed record CodeExtractionResult(string State, string? Code, string? ErrorCode);

// Conservative extraction only: surrounding SMS text never becomes executable
// instructions, and neither body nor rejected candidates appear in the result.
internal static class VerificationCodeExtractor
{
    private const int MaximumBodyLength = 16 * 1024;
    private const int MaximumGap = 32;
    private const RegexOptions Options = RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking;
    private static readonly Regex Labels = new(
        "验证码|校验码|驗證碼|校驗碼|认证码|認證碼|一次性(?:密码|密碼|口令)|动态(?:口令|码)|動態(?:口令|碼)|verification[\\s-]+code|one[\\s-]+time[\\s-]+(?:code|password)|OTP(?:[\\s-]+code)?", Options);
    private static readonly Regex Numbers = new("[0-9]+", Options);
    private static readonly Regex ForwardGap = new("^[\\s:：=\"'“”‘’()（）【】\\[\\]_*#-]*(?:(?:is|是|为|為)[\\s:：=\"'“”‘’()（）【】\\[\\]_*#-]*)?$", Options);
    private static readonly Regex BackwardGap = new("^[\\s(（【\\[]*(?:(?:is(?:\\s+(?:your|the))?|是(?:您|你)?的?|为(?:您|你)?的?|為(?:您|你)?的?)[\\s(（【\\[]*)?$", Options);
    private static readonly Regex AlternativeGap = new("^[\\s,，、/]*(?:(?:or|and|或|或者|和)[\\s,，、/]*)?$", Options);
    private static readonly Regex OtherNumberLabel = new("(?:订单(?:号|编号)?|訂單(?:號|編號)?|手机号|手機號|电话号码|電話號碼|电话|電話|订单金额|金额|金額|日期|账号|帳號|order(?:\\s+(?:number|id))?|phone(?:\\s+number)?|account(?:\\s+number)?)[\\s:：=#-]*$", Options);
    private static readonly Regex Dates = new("(?:19|20)[0-9]{2}[-/.年][0-9]{1,2}[-/.月][0-9]{1,2}日?", Options);

    public static CodeExtractionResult Extract(string body)
    {
        if (body is null || body.Length > MaximumBodyLength)
            return new("invalid_input", null, "verification_body_invalid");
        if (string.IsNullOrWhiteSpace(body)) return new("not_found", null, "verification_code_not_found");

        var labels = Labels.Matches(body).Cast<Match>().Where(label => LabelBoundary(body, label)).ToArray();
        if (labels.Length == 0) return new("not_found", null, "verification_code_not_found");
        var dates = Dates.Matches(body).Cast<Match>().ToArray();
        var numbers = Numbers.Matches(body).Cast<Match>().Where(number => Candidate(body, number, dates)).ToArray();
        var candidates = new HashSet<string>(StringComparer.Ordinal);
        foreach (var label in labels)
        {
            for (var index = 0; index < numbers.Length; index++)
            {
                var number = numbers[index];
                if (!Associated(body, label, number)) continue;
                candidates.Add(number.Value);
                // Explicit alternatives after an associated number are also
                // candidates; never silently choose the first of two codes.
                for (var next = index + 1; next < numbers.Length; next++)
                {
                    var gapStart = numbers[next - 1].Index + numbers[next - 1].Length;
                    var gapLength = numbers[next].Index - gapStart;
                    if (gapLength > MaximumGap || !AlternativeGap.IsMatch(body.Substring(gapStart, gapLength))) break;
                    candidates.Add(numbers[next].Value);
                }
            }
        }
        return candidates.Count switch
        {
            0 => new("not_found", null, "verification_code_not_found"),
            1 => new("found", candidates.Single(), null),
            _ => new("ambiguous", null, "verification_code_ambiguous")
        };
    }

    private static bool Associated(string body, Match label, Match number)
    {
        var labelEnd = label.Index + label.Length;
        var numberEnd = number.Index + number.Length;
        if (number.Index >= labelEnd)
        {
            var gap = number.Index - labelEnd;
            return gap <= MaximumGap && ForwardGap.IsMatch(body.Substring(labelEnd, gap)) &&
                   (number.Index == labelEnd || number.Index == 0 || !AsciiLetter(body[number.Index - 1])) &&
                   (numberEnd == body.Length || !AsciiLetter(body[numberEnd]));
        }
        if (numberEnd <= label.Index)
        {
            var gap = label.Index - numberEnd;
            return gap <= MaximumGap && BackwardGap.IsMatch(body.Substring(numberEnd, gap)) &&
                   (number.Index == 0 || !AsciiLetter(body[number.Index - 1])) &&
                   (numberEnd == label.Index || !AsciiLetter(body[numberEnd]));
        }
        return false;
    }

    private static bool Candidate(string body, Match number, Match[] dates)
    {
        var end = number.Index + number.Length;
        if (number.Length is < 4 or > 8 ||
            AdjacentNumber(body, number.Index, before: true) ||
            AdjacentNumber(body, end, before: false)) return false;
        if (dates.Any(date => number.Index < date.Index + date.Length && end > date.Index)) return false;
        if (number.Length == 8 && DateOnly.TryParseExact(number.Value, "yyyyMMdd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _)) return false;
        var prefixStart = Math.Max(0, number.Index - MaximumGap);
        return !OtherNumberLabel.IsMatch(body.Substring(prefixStart, number.Index - prefixStart));
    }

    private static bool LabelBoundary(string body, Match label)
    {
        return (!AsciiLetter(body[label.Index]) || label.Index == 0 || !AsciiLetter(body[label.Index - 1])) &&
               (!AsciiLetter(body[label.Index + label.Length - 1]) || label.Index + label.Length == body.Length ||
                !AsciiLetter(body[label.Index + label.Length]));
    }

    private static bool AsciiLetter(char value) => value is >= 'A' and <= 'Z' or >= 'a' and <= 'z';

    private static bool AdjacentNumber(string body, int position, bool before)
    {
        if (before)
        {
            if (position == 0) return false;
            position--;
            if (char.IsLowSurrogate(body[position]) && position > 0 && char.IsHighSurrogate(body[position - 1])) position--;
        }
        if (position >= body.Length) return false;
        return CharUnicodeInfo.GetUnicodeCategory(body, position) is
            UnicodeCategory.DecimalDigitNumber or UnicodeCategory.LetterNumber or UnicodeCategory.OtherNumber;
    }
}

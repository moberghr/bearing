using System.Text.RegularExpressions;
using Bearing.Core.Data;

namespace Bearing.Data.Aws;

/// <summary>
/// The one scrub for text that AWS tooling wrote and Bearing is about to show: the SDK's messages (DynamoDB,
/// OpenSearch's sign-in) and the <c>aws</c> CLI's output lines (the Session Manager tunnel). One copy, so a
/// shape of key material learned for one of them is redacted for all.
/// <para>
/// A second line, not the first: sign-in sentences are built from the profile name alone and never pass
/// through here, so there is no path from such text into them (§1.1, §1.9c). Public because the tunnel lives
/// in <c>Bearing.Sessions</c>, which sees no internals of this project.
/// </para>
/// </summary>
public static class AwsErrorText
{
    // An access-key id has a fixed shape (four letters naming the principal type, then 16 more); a secret or
    // token is only recognisable by what precedes it, so those are redacted by label.
    private static readonly Regex AccessKeyId = new(
        @"\b(?:AKIA|ASIA|AIDA|AROA|AGPA|ANPA|ANVA|APKA)[A-Z0-9]{12,}\b", RegexOptions.CultureInvariant);

    private static readonly Regex LabelledSecret = new(
        @"(?<key>aws[_ ]?secret[_ ]?access[_ ]?key|secret[_ ]?access[_ ]?key|secret[_ ]?key|session[_ ]?token|security[_ ]?token|x-amz-security-token|access[_ ]?token|bearer)\s*[=:]\s*(?<value>[^\s,;""']+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>Redact anything in <paramref name="message"/> that looks like AWS key material, then the
    /// connection-string passwords <see cref="SafeErrorText"/> already knows.</summary>
    public static string Scrub(string message)
    {
        var text = AccessKeyId.Replace(message, "***");
        text = LabelledSecret.Replace(text, m => $"{m.Groups["key"].Value}=***");

        return SafeErrorText.Redact(text);
    }
}

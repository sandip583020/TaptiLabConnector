using System.Globalization;

namespace Tapti.LabConnector.Core.Astm;

/// <summary>The host's answer to a query: Sysmex O field 26 "report type".</summary>
public enum OrderReply
{
    /// <summary><c>Q</c>: the order (test codes) follows.</summary>
    Order,

    /// <summary><c>Y</c>: no order for this tube; the analyzer runs its default tests.</summary>
    RunDefault,

    /// <summary><c>X</c>: no order; the analyzer must not aspirate the tube.</summary>
    DoNotRun,
}

/// <summary>Builds the host's order reply (H, O, L) to a Sysmex XN-L host query.</summary>
public static class AstmOrderBuilder
{
    /// <summary>Sysmex XN-L sample id width in O field 3 (right-aligned, space padded).</summary>
    public const int SampleIdWidth = 22;

    private const int OrderFieldCount = 26;
    private static readonly char[] Delimiters = ['|', '\\', '^', '&', '\r', '\n'];

    /// <summary>A code can go into O field 5 unescaped: no ASTM delimiter, CR/LF or blank.</summary>
    public static bool IsValidCode(string? code) =>
        !string.IsNullOrWhiteSpace(code) && code.IndexOfAny(Delimiters) < 0 && code.Trim().Length == code.Length;

    /// <summary>
    /// Records <c>H|\^&amp;|||host</c>, <c>O</c> and <c>L|1|N</c>. O field 3 = <c>^^&lt;id right-aligned in
    /// 22&gt;^&lt;attribute&gt;</c>, field 5 = <c>^^^^CODE</c> joined by <c>\</c> (only for
    /// <see cref="OrderReply.Order"/>), field 7 = <paramref name="now"/> (<c>yyyyMMddHHmmss</c>), field 12 =
    /// <c>N</c> (new order), field 26 = report type <c>Q</c>/<c>Y</c>/<c>X</c>.
    /// </summary>
    /// <exception cref="ArgumentException">An order without codes, or a code containing a delimiter.</exception>
    public static IReadOnlyList<string> Build(AstmQuery query, IReadOnlyList<string> codes, OrderReply reply, string hostName, DateTime now)
    {
        ArgumentNullException.ThrowIfNull(query);
        ArgumentNullException.ThrowIfNull(codes);
        ArgumentNullException.ThrowIfNull(hostName);

        var testField = string.Empty;
        if (reply == OrderReply.Order)
        {
            if (codes.Count == 0)
            {
                throw new ArgumentException("An order reply needs at least one test code.", nameof(codes));
            }
            var invalidIndex = codes.ToList().FindIndex(c => !IsValidCode(c));
            if (invalidIndex >= 0)
            {
                throw new ArgumentException($"Test code \"{codes[invalidIndex]}\" cannot be sent to the analyzer (blank or contains an ASTM delimiter).", nameof(codes));
            }
            testField = string.Join('\\', codes.Select(c => "^^^^" + c));
        }

        var fields = new string[OrderFieldCount];
        Array.Fill(fields, string.Empty);
        fields[0] = "O";
        fields[1] = "1";
        fields[2] = "^^" + Clean(query.SampleId).PadLeft(SampleIdWidth) + "^" + Clean(query.Attribute ?? string.Empty);
        fields[4] = testField;
        fields[6] = now.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        fields[11] = "N";
        fields[25] = reply switch
        {
            OrderReply.Order => "Q",
            OrderReply.RunDefault => "Y",
            OrderReply.DoNotRun => "X",
            _ => throw new ArgumentOutOfRangeException(nameof(reply), reply, "Unknown order reply."),
        };

        return new[]
        {
            "H|\\^&|||" + Clean(hostName),
            string.Join('|', fields),
            "L|1|N",
        };
    }

    private static string Clean(string value) => string.Concat(value.Where(c => Array.IndexOf(Delimiters, c) < 0));
}

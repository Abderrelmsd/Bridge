using DnsClient;
using DnsClient.Protocol;

namespace Bridge.Peppol;

/// <summary>
/// The SML lookup over DNS: a U-NAPTR record with the service <c>Meta:SMP</c> whose expression (<c>!^.*$!https://smp...!</c>)
/// gives the SMP's address. The lowest order, then preference, wins.
/// </summary>
internal sealed class DnsSmlResolver(ILookupClient dns) : ISmlResolver
{
    public DnsSmlResolver()
        : this(new LookupClient())
    {
    }

    public async Task<string?> FindSmpAsync(string smlName, CancellationToken cancellationToken = default)
    {
        var answer = await dns.QueryAsync(smlName, QueryType.NAPTR, QueryClass.IN, cancellationToken).ConfigureAwait(false);
        return answer.HasError ? null : Pick(answer.Answers.OfType<NAPtrRecord>().Select(r => (r.Order, r.Preference, r.Services, r.RegularExpression)));
    }

    internal static string? Pick(IEnumerable<(int Order, int Preference, string Services, string Expression)> records) =>
        records
            .Where(r => string.Equals(r.Services, "Meta:SMP", StringComparison.OrdinalIgnoreCase))
            .OrderBy(r => r.Order).ThenBy(r => r.Preference)
            .Select(r => Address(r.Expression))
            .FirstOrDefault(a => a is not null);

    /// <summary>The replacement of a U-NAPTR expression, whose first character is the delimiter: <c>!^.*$!address!</c>.</summary>
    internal static string? Address(string expression)
    {
        if (expression.Length < 3)
        {
            return null;
        }

        var parts = expression.Split(expression[0]);
        return parts.Length >= 3 && parts[2].StartsWith("http", StringComparison.OrdinalIgnoreCase) ? parts[2] : null;
    }
}

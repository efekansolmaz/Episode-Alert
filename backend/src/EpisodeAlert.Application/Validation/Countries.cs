using EpisodeAlert.Application.Contracts;

namespace EpisodeAlert.Application.Validation;

/// <summary>Countries supported for region selection (ISO 3166-1 alpha-2).</summary>
public static class Countries
{
    private static readonly (string Code, string Name)[] All =
    [
        ("AR", "Argentina"), ("AT", "Austria"), ("AU", "Australia"), ("AZ", "Azerbaijan"), ("BE", "Belgium"),
        ("BG", "Bulgaria"), ("BR", "Brazil"), ("CA", "Canada"), ("CH", "Switzerland"), ("CL", "Chile"),
        ("CN", "China"), ("CO", "Colombia"), ("CZ", "Czechia"), ("DE", "Germany"), ("DK", "Denmark"),
        ("EG", "Egypt"), ("ES", "Spain"), ("FI", "Finland"), ("FR", "France"), ("GB", "United Kingdom"),
        ("GR", "Greece"), ("HK", "Hong Kong"), ("HU", "Hungary"), ("ID", "Indonesia"), ("IE", "Ireland"),
        ("IL", "Israel"), ("IN", "India"), ("IT", "Italy"), ("JP", "Japan"), ("KR", "South Korea"),
        ("KZ", "Kazakhstan"), ("MX", "Mexico"), ("MY", "Malaysia"), ("NG", "Nigeria"), ("NL", "Netherlands"),
        ("NO", "Norway"), ("NZ", "New Zealand"), ("PE", "Peru"), ("PH", "Philippines"), ("PK", "Pakistan"),
        ("PL", "Poland"), ("PT", "Portugal"), ("RO", "Romania"), ("RS", "Serbia"), ("RU", "Russia"),
        ("SA", "Saudi Arabia"), ("SE", "Sweden"), ("SG", "Singapore"), ("TH", "Thailand"), ("TR", "Türkiye"),
        ("TW", "Taiwan"), ("UA", "Ukraine"), ("AE", "United Arab Emirates"), ("US", "United States"),
        ("VN", "Vietnam"), ("ZA", "South Africa"),
    ];

    private static readonly HashSet<string> Codes = All.Select(c => c.Code).ToHashSet(StringComparer.Ordinal);

    public static bool IsSupported(string? code) => code is not null && Codes.Contains(code);

    public static bool TryNormalize(string? code, out string normalized)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            normalized = string.Empty;
            return false;
        }

        var candidate = code.Trim().ToUpperInvariant();
        if (Codes.Contains(candidate))
        {
            normalized = candidate;
            return true;
        }

        normalized = string.Empty;
        return false;
    }

    public static IReadOnlyList<RegionDto> List() => All.OrderBy(c => c.Name).Select(c => new RegionDto(c.Code, c.Name)).ToList();
}

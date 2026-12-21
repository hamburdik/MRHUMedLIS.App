namespace MRHUMedLIS.App.Models;

/// <summary>
/// The barangays of Sarangani Province grouped under the municipality that owns them, so the Patient Laboratory
/// Request page can scope the two dropdowns to each other: a barangay picked from the list narrows the municipality
/// to the one that owns it, and a municipality picked first narrows the barangay list to its own. Municipality
/// entries always carry the province and its zip code because that is the text printed in the patient address.
/// Barangay names shared by several municipalities stay ambiguous on purpose, so a barangay only moves the
/// municipality when exactly one owns it, and a typed name the list does not know is never rejected: the operator
/// may describe a sitio or a renamed barangay that the page cannot place.
/// </summary>
public static class SaranganiGeography
{
    public const string Province = "Sarangani Province";
    public const string DefaultMunicipality = "Malungon";

    /// <summary>The municipality entries in the order the dropdown lists them.</summary>
    public static readonly (string Name, string Zip)[] Municipalities =
    [
        ("Alabel", "9501"), ("Maasim", "9502"), ("Malungon", "9503"), ("Kiamba", "9514"),
        ("Maitum", "9515"), ("Malapatan", "9516"), ("Glan", "9517")
    ];

    private static readonly Dictionary<string, string[]> ByMunicipality = new(StringComparer.Ordinal)
    {
        ["Alabel"] =
        [
            "Alegria", "Bagacay", "Baluntay", "Datal Anggas", "Domolok", "Kawas", "Ladol", "Maribulan",
            "Pag-asa", "Paraiso", "Poblacion", "Spring", "Tokawal"
        ],
        ["Glan"] =
        [
            "Baliton", "Batotuling", "Batulaki", "Big Margus", "Burias", "Cablalan", "Calabanit", "Calpidong",
            "Congan", "Cross", "Datalbukay", "E. Alegado", "Glan Padidu", "Gumasa", "Ilaya", "Kaltuad",
            "Kapatan", "Lago", "Laguimit", "Mudan", "New Aklan", "Pangyan", "Poblacion", "Rio del Pilar",
            "San Jose", "San Vicente", "Small Margus", "Sufatubo", "Taluya", "Tango", "Tapon"
        ],
        ["Kiamba"] =
        [
            "Badtasan", "Datu Dani", "Gasi", "Kapate", "Katubao", "Kayupo", "Kling", "Lagundi", "Lebe",
            "Lomuyon", "Luma", "Maligang", "Nalus", "Poblacion", "Salakit", "Suli", "Tablao", "Tamadang",
            "Tambilil"
        ],
        ["Maasim"] =
        [
            "Amsipit", "Bales", "Colon", "Daliao", "Kabatiol", "Kablacan", "Kamanga", "Kanalo", "Lumasal",
            "Lumatil", "Malbang", "Nomoh", "Pananag", "Poblacion", "Seven Hills", "Tinoto"
        ],
        ["Maitum"] =
        [
            "Bati-an", "Kalaneg", "Kalaong", "Kiambing", "Kiayap", "Mabay", "Maguling", "Malalag", "Mindupok",
            "New La Union", "Old Poblacion", "Pangi", "Pinol", "Sison", "Ticulab", "Tuanadatu", "Upo", "Wali",
            "Zion"
        ],
        ["Malapatan"] =
        [
            "Daan Suyan", "Kihan", "Kinam", "Libi", "Lun Masla", "Lun Padidu", "Patag", "Poblacion",
            "Sapu Masla", "Sapu Padidu", "Tuyan", "Upper Suyan"
        ],
        ["Malungon"] =
        [
            "Alkikan", "Ampon", "Atlae", "B'Laan", "Banahaw", "Banate", "Datal Batong", "Datal Bila",
            "Datal Tampal", "J. P. Laurel", "Kawayan", "Kibala", "Kiblat", "Kinabalan", "Lower Mainit",
            "Lutay", "Malabod", "Malalag Cogon", "Malandag", "Malungon Gamay", "Nagpan", "Panamin",
            "Poblacion", "San Juan", "San Miguel", "San Roque", "Talus", "Tamban", "Upper Biangan",
            "Upper Lumabat", "Upper Mainit"
        ]
    };

    public static IReadOnlyList<string> Items => Municipalities.Select(municipality => Item(municipality.Name)).ToList();

    public static string Item(string name)
    {
        var match = Municipalities.FirstOrDefault(entry => Key(entry.Name) == Key(name));
        return match.Name is null ? name.Trim() : $"{match.Name}, {Province} {match.Zip}";
    }

    /// <summary>The bare municipality in front of the province, so a typed name and a full entry compare equal.</summary>
    public static string NameOf(string text)
    {
        var comma = text.IndexOf(',');
        return (comma < 0 ? text : text[..comma]).Trim();
    }

    public static bool IsKnownMunicipality(string text) =>
        ByMunicipality.ContainsKey(NameOf(text)) && Key(NameOf(text)).Length > 0;

    public static IReadOnlyList<string> BarangaysOf(string municipalityText) =>
        ByMunicipality.TryGetValue(NameOf(municipalityText), out var barangays)
            ? barangays
            : AllBarangays();

    public static IReadOnlyList<string> AllBarangays() => KnownBarangays;

    /// <summary>The municipalities that own a barangay name, empty when the page has never heard of it.</summary>
    public static IReadOnlyList<string> OwnersOf(string barangay)
    {
        var key = Key(barangay);
        if (key.Length == 0) return [];
        return Municipalities.Select(municipality => municipality.Name)
            .Where(name => ByMunicipality[name].Any(entry => Key(entry) == key))
            .ToList();
    }

    /// <summary>
    /// The municipality a barangay implies: its only owner, or the current one when that municipality also owns the
    /// barangay, so a name shared by several towns does not move the entry away from the town already chosen.
    /// </summary>
    public static string? ResolveMunicipality(string barangay, string currentMunicipality)
    {
        var owners = OwnersOf(barangay);
        if (owners.Count == 0) return null;
        if (owners.Count == 1) return owners[0];
        var current = NameOf(currentMunicipality);
        return owners.Any(owner => Key(owner) == Key(current)) ? current : null;
    }

    public static bool IsKnownBarangay(string barangay) => OwnersOf(barangay).Count > 0;

    /// <summary>True when both names are known to the page and the barangay does not belong to the municipality.</summary>
    public static bool IsMismatch(string barangay, string municipality)
    {
        var owners = OwnersOf(barangay);
        return owners.Count > 0 && IsKnownMunicipality(municipality)
            && !owners.Any(owner => Key(owner) == Key(NameOf(municipality)));
    }

    // Written without letters or digits, so Bla'an, Blaan, "J. P. Laurel" and "J.P. Laurel" agree.
    private static string Key(string text) => new([.. text.Where(char.IsLetterOrDigit).Select(char.ToLowerInvariant)]);

    private static readonly List<string> KnownBarangays = [.. ByMunicipality.Values
        .SelectMany(barangays => barangays).Distinct(StringComparer.OrdinalIgnoreCase)
        .Order(StringComparer.OrdinalIgnoreCase)];
}

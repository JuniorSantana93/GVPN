using System.Text.RegularExpressions;

namespace GVPN.Services;

/// <summary>Portuguese (Brazil) display names for countries used by server catalogs.</summary>
internal static class CountryNamesPtBr
{
    private static readonly IReadOnlyDictionary<string, string> Names = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["AD"] = "Andorra", ["AE"] = "Emirados Árabes Unidos", ["AF"] = "Afeganistão", ["AL"] = "Albânia",
        ["AM"] = "Armênia", ["AO"] = "Angola", ["AR"] = "Argentina", ["AT"] = "Áustria",
        ["AU"] = "Austrália", ["AZ"] = "Azerbaijão", ["BA"] = "Bósnia e Herzegovina", ["BD"] = "Bangladesh",
        ["BE"] = "Bélgica", ["BG"] = "Bulgária", ["BH"] = "Barein", ["BO"] = "Bolívia",
        ["BR"] = "Brasil", ["BY"] = "Belarus", ["CA"] = "Canadá", ["CH"] = "Suíça",
        ["CI"] = "Costa do Marfim", ["CL"] = "Chile", ["CN"] = "China", ["CO"] = "Colômbia",
        ["CR"] = "Costa Rica", ["CY"] = "Chipre", ["CZ"] = "Tchéquia", ["DE"] = "Alemanha",
        ["DK"] = "Dinamarca", ["DZ"] = "Argélia", ["EC"] = "Equador", ["EE"] = "Estônia",
        ["EG"] = "Egito", ["ES"] = "Espanha", ["FI"] = "Finlândia", ["FR"] = "França",
        ["GB"] = "Reino Unido", ["GE"] = "Geórgia", ["GH"] = "Gana", ["GR"] = "Grécia",
        ["GT"] = "Guatemala", ["HK"] = "Hong Kong", ["HN"] = "Honduras", ["HR"] = "Croácia",
        ["HU"] = "Hungria", ["ID"] = "Indonésia", ["IE"] = "Irlanda", ["IL"] = "Israel",
        ["IN"] = "Índia", ["IQ"] = "Iraque", ["IS"] = "Islândia", ["IT"] = "Itália",
        ["JO"] = "Jordânia", ["JP"] = "Japão", ["KE"] = "Quênia", ["KG"] = "Quirguistão",
        ["KH"] = "Camboja", ["KR"] = "Coreia do Sul", ["KW"] = "Kuwait", ["KZ"] = "Cazaquistão",
        ["LB"] = "Líbano", ["LK"] = "Sri Lanka", ["LT"] = "Lituânia", ["LU"] = "Luxemburgo",
        ["LV"] = "Letônia", ["MA"] = "Marrocos", ["MD"] = "Moldávia", ["ME"] = "Montenegro",
        ["MK"] = "Macedônia do Norte", ["MN"] = "Mongólia", ["MT"] = "Malta", ["MX"] = "México",
        ["MY"] = "Malásia", ["NG"] = "Nigéria", ["NI"] = "Nicarágua", ["NL"] = "Países Baixos",
        ["NO"] = "Noruega", ["NZ"] = "Nova Zelândia", ["OM"] = "Omã", ["PA"] = "Panamá",
        ["PE"] = "Peru", ["PH"] = "Filipinas", ["PK"] = "Paquistão", ["PL"] = "Polônia",
        ["PR"] = "Porto Rico", ["PT"] = "Portugal", ["PY"] = "Paraguai", ["QA"] = "Catar",
        ["RO"] = "Romênia", ["RS"] = "Sérvia", ["RU"] = "Rússia", ["SA"] = "Arábia Saudita",
        ["SE"] = "Suécia", ["SG"] = "Singapura", ["SI"] = "Eslovênia", ["SK"] = "Eslováquia",
        ["SV"] = "El Salvador", ["TH"] = "Tailândia", ["TN"] = "Tunísia", ["TR"] = "Turquia",
        ["TW"] = "Taiwan", ["UA"] = "Ucrânia", ["US"] = "Estados Unidos", ["UY"] = "Uruguai",
        ["UK"] = "Reino Unido", ["UZ"] = "Uzbequistão", ["VN"] = "Vietnã", ["XK"] = "Kosovo",
        ["ZA"] = "África do Sul"
    };

    public static string Get(string? iso2)
    {
        string code = iso2?.Trim().ToUpperInvariant() ?? "";
        return Names.TryGetValue(code, out string? name) ? name : $"País {code}";
    }

    public static string GetServerName(string name, string countryCode)
    {
        Match number = Regex.Match(name ?? "", @"(\d+)$");
        string country = Get(countryCode);
        return number.Success ? $"{country} #{number.Groups[1].Value}" : country;
    }
}


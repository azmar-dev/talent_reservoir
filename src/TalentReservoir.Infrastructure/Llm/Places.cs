using System.Text.RegularExpressions;

namespace TalentReservoir.Infrastructure.Llm;

/// <summary>
/// Country and region names, so an address line can keep "City, Country" (doc 04 §3). Generic world data, nothing
/// organization-specific (rule 15). A plain list rather than RegionInfo, so it works without ICU data.
/// </summary>
public static partial class Places
{
    private static readonly HashSet<string> Countries = new(StringComparer.OrdinalIgnoreCase)
    {
        "Afghanistan", "Albania", "Algeria", "Andorra", "Angola", "Antigua and Barbuda", "Argentina", "Armenia", "Australia", "Austria",
        "Azerbaijan", "Bahamas", "Bahrain", "Bangladesh", "Barbados", "Belarus", "Belgium", "Belize", "Benin", "Bhutan", "Bolivia",
        "Bosnia and Herzegovina", "Botswana", "Brazil", "Brunei", "Bulgaria", "Burkina Faso", "Burundi", "Cabo Verde", "Cape Verde",
        "Cambodia", "Cameroon", "Canada", "Central African Republic", "Chad", "Chile", "China", "Colombia", "Comoros", "Congo",
        "Costa Rica", "Croatia", "Cuba", "Cyprus", "Czechia", "Czech Republic", "Denmark", "Djibouti", "Dominica", "Dominican Republic",
        "Ecuador", "Egypt", "El Salvador", "Equatorial Guinea", "Eritrea", "Estonia", "Eswatini", "Ethiopia", "Fiji", "Finland", "France",
        "Gabon", "Gambia", "Georgia", "Germany", "Ghana", "Greece", "Grenada", "Guatemala", "Guinea", "Guinea-Bissau", "Guyana", "Haiti",
        "Honduras", "Hungary", "Iceland", "India", "Indonesia", "Iran", "Iraq", "Ireland", "Israel", "Italy", "Ivory Coast", "Jamaica",
        "Japan", "Jordan", "Kazakhstan", "Kenya", "Kiribati", "Kosovo", "Kuwait", "Kyrgyzstan", "Laos", "Latvia", "Lebanon", "Lesotho",
        "Liberia", "Libya", "Liechtenstein", "Lithuania", "Luxembourg", "Madagascar", "Malawi", "Malaysia", "Maldives", "Mali", "Malta",
        "Marshall Islands", "Mauritania", "Mauritius", "Mexico", "Micronesia", "Moldova", "Monaco", "Mongolia", "Montenegro", "Morocco",
        "Mozambique", "Myanmar", "Namibia", "Nauru", "Nepal", "Netherlands", "New Zealand", "Nicaragua", "Niger", "Nigeria", "North Korea",
        "North Macedonia", "Norway", "Oman", "Pakistan", "Palau", "Palestine", "Panama", "Papua New Guinea", "Paraguay", "Peru",
        "Philippines", "Poland", "Portugal", "Qatar", "Romania", "Russia", "Rwanda", "Saint Lucia", "Samoa", "San Marino",
        "Saudi Arabia", "Senegal", "Serbia", "Seychelles", "Sierra Leone", "Singapore", "Slovakia", "Slovenia", "Solomon Islands",
        "Somalia", "South Africa", "South Korea", "Korea", "South Sudan", "Spain", "Sri Lanka", "Sudan", "Suriname", "Sweden",
        "Switzerland", "Syria", "Taiwan", "Tajikistan", "Tanzania", "Thailand", "Timor-Leste", "Togo", "Tonga", "Trinidad and Tobago",
        "Tunisia", "Turkey", "Türkiye", "Turkiye", "Turkmenistan", "Tuvalu", "Uganda", "Ukraine", "United Arab Emirates", "UAE",
        "United Kingdom", "UK", "United States", "USA", "US", "Uruguay", "Uzbekistan", "Vanuatu", "Venezuela", "Vietnam", "Yemen",
        "Zambia", "Zimbabwe", "England", "Scotland", "Wales", "Northern Ireland", "Kurdistan",
        // Arabic and Kurdish
        "العراق", "سوريا", "لبنان", "الأردن", "مصر", "السعودية", "الكويت", "قطر", "البحرين", "الإمارات", "عمان", "اليمن", "ليبيا",
        "تونس", "الجزائر", "المغرب", "السودان", "فلسطين", "تركيا", "إيران", "كردستان", "إقليم كردستان", "عێراق", "کوردستان",
        "هەرێمی کوردستان", "ئێران", "تورکیا", "سووریا",
    };

    /// <summary>A country, or a part named as a region ("Kurdistan Region", "Ontario Province", "Basra Governorate").</summary>
    public static bool IsCountryOrRegion(string part) => Countries.Contains(part.Trim()) || RegionWord().IsMatch(part.Trim());

    /// <summary>One or two words, then a region word last ("Kurdistan Region"); or a region word first in Arabic/Kurdish ("محافظة أربيل").</summary>
    [GeneratedRegex(@"(?i)^(?:\p{L}[\p{L}\p{M}'’-]*[ \t]+){1,2}(?:region|province|governorate|oblast|prefecture|emirate)$|^(?:محافظة|إقليم|پارێزگای|هەرێمی)[ \t]+\p{L}[\p{L}\p{M}'’-]*$",
        RegexOptions.CultureInvariant, 1000)]
    private static partial Regex RegionWord();
}

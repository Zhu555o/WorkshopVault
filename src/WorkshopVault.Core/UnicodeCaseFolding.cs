using System.Globalization;
using System.Text;

namespace WorkshopVault.Core;

/// <summary>Unicode default full folding for path comparisons. Never fold lexical credential keys.</summary>
internal static class UnicodeCaseFolding
{
    // Unicode 17.0 CaseFolding.txt (C + F, not Turkic T), see notices/sources.txt.
    // Decompose first (D145): most expansions, including dotted I and Greek
    // iota subscripts, then need only a single mapping per decomposed rune.
    internal static string Fold(string value, NormalizationForm decomposition = NormalizationForm.FormD) =>
        FoldCore(value, decomposition, stripIgnorables: false);

    // Reserved internal filename comparison key: NFKD + strip HFS+/Default_Ignorable/Format/Control
    // code points + Unicode 17.0 C+F full case-folding + NFC.
    internal static string FoldForReservedNameComparison(string value) =>
        FoldCore(value, NormalizationForm.FormKD, stripIgnorables: true);

    // Covers Apple HFS+ UCStringCompareData.h / FastUnicodeCompare ignorable code points
    // (U+200C..U+200F, U+202A..U+202E, U+206A..U+206F, U+FEFF), C0/C1 controls,
    // Unicode 17.0 Default_Ignorable_Code_Point ranges, and all UnicodeCategory.Format characters.
    internal static bool IsIgnorable(Rune rune)
    {
        var v = rune.Value;
        return v is
            <= 0x001F or
            (>= 0x007F and <= 0x009F) or
            0x00AD or
            0x034F or
            0x061C or
            (>= 0x115F and <= 0x1160) or
            (>= 0x17B4 and <= 0x17B5) or
            (>= 0x180B and <= 0x180F) or
            (>= 0x200B and <= 0x200F) or
            (>= 0x202A and <= 0x202E) or
            (>= 0x2060 and <= 0x206F) or
            0x3164 or
            (>= 0xFE00 and <= 0xFE0F) or
            0xFEFF or
            0xFFA0 or
            (>= 0xFFF0 and <= 0xFFF8) or
            (>= 0x1BCA0 and <= 0x1BCA3) or
            (>= 0x1D173 and <= 0x1D17A) or
            (>= 0xE0000 and <= 0xE0FFF) ||
            Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.Control;
    }

    private static string FoldCore(string value, NormalizationForm decomposition, bool stripIgnorables)
    {
        var result = new StringBuilder(value.Length);
        foreach (var rune in value.Normalize(decomposition).EnumerateRunes())
        {
            if (stripIgnorables && IsIgnorable(rune)) continue;
            var expansion = rune.Value switch
            {
                0x00DF or 0x1E9E => "ss",
                0x0149 => "\u02BCn",
                0x0587 => "\u0565\u0582",
                0x1E9A => "a\u02BE",
                0xFB00 => "ff", 0xFB01 => "fi", 0xFB02 => "fl",
                0xFB03 => "ffi", 0xFB04 => "ffl", 0xFB05 or 0xFB06 => "st",
                0xFB13 => "\u0574\u0576", 0xFB14 => "\u0574\u0565", 0xFB15 => "\u0574\u056B",
                0xFB16 => "\u057E\u0576", 0xFB17 => "\u0574\u056D",
                _ => null
            };
            if (expansion != null) result.Append(expansion);
            else result.Append(FoldSingle(rune));
        }
        return result.ToString().Normalize(NormalizationForm.FormC);
    }

    // Differences from invariant lowercase after decomposition. Include newer
    // common mappings explicitly so older system ICU tables agree on these names.
    private static Rune FoldSingle(Rune rune) => new(rune.Value switch
    {
        0x00B5 => 0x03BC, 0x017F => 's', 0x0345 => 0x03B9, 0x03C2 => 0x03C3,
        0x03D0 => 0x03B2, 0x03D1 => 0x03B8, 0x03D5 => 0x03C6, 0x03D6 => 0x03C0,
        0x03F0 => 0x03BA, 0x03F1 => 0x03C1, 0x03F5 => 0x03B5,
        >= 0x13A0 and <= 0x13F5 => rune.Value, // Cherokee folds to uppercase.
        >= 0x13F8 and <= 0x13FD => rune.Value - 8,
        >= 0xAB70 and <= 0xABBF => rune.Value - 0x97D0,
        0x1C80 => 0x0432, 0x1C81 => 0x0434, 0x1C82 => 0x043E, 0x1C83 => 0x0441,
        0x1C84 or 0x1C85 => 0x0442, 0x1C86 => 0x044A, 0x1C87 => 0x0463, 0x1C88 => 0xA64B,
        0x2C2F => 0x2C5F, 0xA7CB => 0x0264, 0xA7DC => 0x019B,
        0x1C89 or 0xA7C0 or 0xA7C7 or 0xA7C9 or 0xA7CC or 0xA7CE or 0xA7D0 or
            0xA7D2 or 0xA7D4 or 0xA7D6 or 0xA7D8 or 0xA7DA or 0xA7F5 => rune.Value + 1,
        >= 0x10570 and <= 0x1057A or >= 0x1057C and <= 0x1058A or
            >= 0x1058C and <= 0x10592 or >= 0x10594 and <= 0x10595 => rune.Value + 0x27,
        >= 0x10D50 and <= 0x10D65 => rune.Value + 0x20,
        >= 0x16EA0 and <= 0x16EB8 => rune.Value + 0x1B,
        _ => Rune.ToLowerInvariant(rune).Value
    });
}

namespace Indiko.Imaging.Processing.Quantization;

/// <summary>
/// The 110 colours of Werner's Nomenclature of Colours (1821): entry <c>i</c> is Werner's number
/// <c>i + 1</c>.
/// </summary>
/// <remarks>
/// The values are averages sampled by Nicholas Rougeux from scans of the hand-painted swatches in
/// the 1821 second edition of Werner's Nomenclature of Colours (online edition at
/// https://www.c82.net/werner), and were published as a CC0 (public-domain) dataset by Robert
/// Rothenberg.
/// </remarks>
public static class WernerPalette
{
    /// <summary>The colours, opaque, in Werner's order.</summary>
    public static IReadOnlyList<Rgba8> Colors { get; } = new Rgba8[]
    {
        new(0xF1, 0xE9, 0xCD, 255), // 1 Snow White
        new(0xF2, 0xE7, 0xCF, 255), // 2 Reddish White
        new(0xEC, 0xE6, 0xD0, 255), // 3 Purplish White
        new(0xF2, 0xEA, 0xCC, 255), // 4 Yellowish White
        new(0xF3, 0xE9, 0xCA, 255), // 5 Orange-coloured White
        new(0xF2, 0xEB, 0xCD, 255), // 6 Greenish White
        new(0xE6, 0xE1, 0xC9, 255), // 7 Skimmed-milk White
        new(0xE2, 0xDD, 0xC6, 255), // 8 Greyish White
        new(0xCB, 0xC8, 0xB7, 255), // 9 Ash Grey
        new(0xBF, 0xBB, 0xB0, 255), // 10 Smoke Grey
        new(0xBE, 0xBE, 0xB3, 255), // 11 French Grey
        new(0xB7, 0xB5, 0xAC, 255), // 12 Pearl Grey
        new(0xBA, 0xB1, 0x91, 255), // 13 Yellowish Grey
        new(0x9C, 0x9D, 0x9A, 255), // 14 Bluish Grey
        new(0x8A, 0x8D, 0x84, 255), // 15 Greenish Grey
        new(0x5B, 0x5C, 0x61, 255), // 16 Blackish Grey
        new(0x55, 0x51, 0x52, 255), // 17 Greyish Black
        new(0x41, 0x3F, 0x44, 255), // 18 Bluish Black
        new(0x45, 0x44, 0x45, 255), // 19 Greenish Black
        new(0x42, 0x39, 0x37, 255), // 20 Pitch or Brownish Black
        new(0x43, 0x36, 0x35, 255), // 21 Reddish Black
        new(0x25, 0x20, 0x24, 255), // 22 Ink Black
        new(0x24, 0x1F, 0x20, 255), // 23 Velvet Black
        new(0x28, 0x1F, 0x3F, 255), // 24 Scotch Blue
        new(0x1C, 0x19, 0x49, 255), // 25 Prussian Blue
        new(0x4F, 0x63, 0x8D, 255), // 26 Indigo Blue
        new(0x38, 0x38, 0x67, 255), // 27 China Blue
        new(0x5C, 0x6B, 0x8F, 255), // 28 Azure Blue
        new(0x65, 0x7A, 0xBB, 255), // 29 Ultramarine Blue
        new(0x6F, 0x88, 0xAF, 255), // 30 Flax-flower Blue
        new(0x79, 0x94, 0xB5, 255), // 31 Berlin Blue
        new(0x6F, 0xB5, 0xA8, 255), // 32 Verditter Blue
        new(0x71, 0x9B, 0xA2, 255), // 33 Greenish Blue
        new(0x8A, 0xA1, 0xA6, 255), // 34 Greyish Blue
        new(0xD0, 0xD5, 0xD3, 255), // 35 Bluish Lilac Purple
        new(0x85, 0x90, 0xAE, 255), // 36 Bluish Purple
        new(0x3A, 0x2F, 0x52, 255), // 37 Violet Purple
        new(0x39, 0x33, 0x4A, 255), // 38 Pansy Purple
        new(0x6C, 0x6D, 0x94, 255), // 39 Campanula Purple
        new(0x58, 0x4C, 0x77, 255), // 40 Imperial Purple
        new(0x53, 0x35, 0x52, 255), // 41 Auricula Purple
        new(0x46, 0x37, 0x59, 255), // 42 Plum Purple
        new(0xBF, 0xBA, 0xC0, 255), // 43 Red Lilac Purple
        new(0x77, 0x74, 0x7F, 255), // 44 Lavender Purple
        new(0x4A, 0x47, 0x5C, 255), // 45 Pale Blackish Purple
        new(0xB8, 0xBF, 0xAF, 255), // 46 Celandine Green
        new(0xB2, 0xB5, 0x99, 255), // 47 Mountain Green
        new(0x97, 0x9C, 0x84, 255), // 48 Leek Green
        new(0x5D, 0x61, 0x61, 255), // 49 Blackish Green
        new(0x61, 0xAC, 0x86, 255), // 50 Verdigris Green
        new(0xA4, 0xB6, 0xA7, 255), // 51 Bluish Green
        new(0xAD, 0xBA, 0x98, 255), // 52 Apple Green
        new(0x93, 0xB7, 0x78, 255), // 53 Emerald Green
        new(0x7D, 0x8C, 0x55, 255), // 54 Grass Green
        new(0x33, 0x43, 0x1E, 255), // 55 Duck Green
        new(0x7C, 0x86, 0x35, 255), // 56 Sap Green
        new(0x8E, 0x98, 0x49, 255), // 57 Pistachio Green
        new(0xC2, 0xC1, 0x90, 255), // 58 Asparagus Green
        new(0x67, 0x76, 0x5B, 255), // 59 Olive Green
        new(0xAB, 0x92, 0x4B, 255), // 60 Oil Green
        new(0xC8, 0xC7, 0x6F, 255), // 61 Siskin Green
        new(0xCC, 0xC0, 0x50, 255), // 62 Sulphur Yellow
        new(0xEB, 0xDD, 0x99, 255), // 63 Primrose Yellow
        new(0xAB, 0x96, 0x49, 255), // 64 Wax Yellow
        new(0xDB, 0xC3, 0x64, 255), // 65 Lemon Yellow
        new(0xE6, 0xD0, 0x58, 255), // 66 Gamboge Yellow
        new(0xEA, 0xD6, 0x65, 255), // 67 King's Yellow
        new(0xD0, 0x9B, 0x2C, 255), // 68 Saffron Yellow
        new(0xA3, 0x66, 0x29, 255), // 69 Gallstone Yellow
        new(0xA7, 0x7D, 0x35, 255), // 70 Honey Yellow
        new(0xF0, 0xD6, 0x96, 255), // 71 Straw Yellow
        new(0xD7, 0xC4, 0x85, 255), // 72 Wine Yellow
        new(0xF1, 0xD2, 0x8C, 255), // 73 Sienna Yellow
        new(0xEF, 0xCC, 0x83, 255), // 74 Ochre Yellow
        new(0xF3, 0xDA, 0xA7, 255), // 75 Cream Yellow
        new(0xDF, 0xA8, 0x37, 255), // 76 Dutch Orange
        new(0xEB, 0xBC, 0x71, 255), // 77 Buff Orange
        new(0xD1, 0x7C, 0x3F, 255), // 78 Orpiment Orange
        new(0x92, 0x46, 0x2F, 255), // 79 Brownish Orange
        new(0xBE, 0x72, 0x49, 255), // 80 Reddish Orange
        new(0xBB, 0x60, 0x3C, 255), // 81 Deep Reddish Orange
        new(0xC7, 0x6B, 0x4A, 255), // 82 Tile Red
        new(0xA7, 0x55, 0x36, 255), // 83 Hyacinth Red
        new(0xB6, 0x3E, 0x36, 255), // 84 Scarlet Red
        new(0xB5, 0x49, 0x3A, 255), // 85 Vermilion Red
        new(0xCD, 0x6D, 0x57, 255), // 86 Aurora Red
        new(0x71, 0x15, 0x18, 255), // 87 Arterial Blood Red
        new(0xE9, 0xC4, 0x9D, 255), // 88 Flesh Red
        new(0xEE, 0xDA, 0xC3, 255), // 89 Rose Red
        new(0xEE, 0xCF, 0xBF, 255), // 90 Peach Blossom Red
        new(0xCE, 0x53, 0x6B, 255), // 91 Carmine Red
        new(0xB7, 0x4A, 0x70, 255), // 92 Lake Red
        new(0xB7, 0x75, 0x7C, 255), // 93 Crimson Red
        new(0x61, 0x27, 0x41, 255), // 94 Purplish Red
        new(0x7A, 0x48, 0x48, 255), // 95 Cochineal Red
        new(0x3F, 0x30, 0x33, 255), // 96 Veinous Blood Red
        new(0x8D, 0x74, 0x6F, 255), // 97 Brownish Purple Red
        new(0x4D, 0x36, 0x35, 255), // 98 Chocolate Red
        new(0x6E, 0x3B, 0x31, 255), // 99 Brownish Red
        new(0x86, 0x47, 0x35, 255), // 100 Deep Orange-coloured Brown
        new(0x55, 0x3D, 0x3A, 255), // 101 Deep Reddish Brown
        new(0x61, 0x39, 0x36, 255), // 102 Umber Brown
        new(0x7A, 0x4B, 0x3A, 255), // 103 Chesnut Brown
        new(0x94, 0x69, 0x43, 255), // 104 Yellowish Brown
        new(0xC3, 0x9E, 0x6D, 255), // 105 Wood Brown
        new(0x51, 0x3E, 0x32, 255), // 106 Liver Brown
        new(0x8B, 0x78, 0x59, 255), // 107 Hair Brown
        new(0x9B, 0x85, 0x6B, 255), // 108 Broccoli Brown
        new(0x76, 0x60, 0x51, 255), // 109 Clove Brown
        new(0x45, 0x3B, 0x32, 255), // 110 Blackish Brown
    };

    /// <summary>The English names, in the same order as <see cref="Colors"/>.</summary>
    public static IReadOnlyList<string> Names { get; } = new[]
    {
        "Snow White",
        "Reddish White",
        "Purplish White",
        "Yellowish White",
        "Orange-coloured White",
        "Greenish White",
        "Skimmed-milk White",
        "Greyish White",
        "Ash Grey",
        "Smoke Grey",
        "French Grey",
        "Pearl Grey",
        "Yellowish Grey",
        "Bluish Grey",
        "Greenish Grey",
        "Blackish Grey",
        "Greyish Black",
        "Bluish Black",
        "Greenish Black",
        "Pitch or Brownish Black",
        "Reddish Black",
        "Ink Black",
        "Velvet Black",
        "Scotch Blue",
        "Prussian Blue",
        "Indigo Blue",
        "China Blue",
        "Azure Blue",
        "Ultramarine Blue",
        "Flax-flower Blue",
        "Berlin Blue",
        "Verditter Blue",
        "Greenish Blue",
        "Greyish Blue",
        "Bluish Lilac Purple",
        "Bluish Purple",
        "Violet Purple",
        "Pansy Purple",
        "Campanula Purple",
        "Imperial Purple",
        "Auricula Purple",
        "Plum Purple",
        "Red Lilac Purple",
        "Lavender Purple",
        "Pale Blackish Purple",
        "Celandine Green",
        "Mountain Green",
        "Leek Green",
        "Blackish Green",
        "Verdigris Green",
        "Bluish Green",
        "Apple Green",
        "Emerald Green",
        "Grass Green",
        "Duck Green",
        "Sap Green",
        "Pistachio Green",
        "Asparagus Green",
        "Olive Green",
        "Oil Green",
        "Siskin Green",
        "Sulphur Yellow",
        "Primrose Yellow",
        "Wax Yellow",
        "Lemon Yellow",
        "Gamboge Yellow",
        "King's Yellow",
        "Saffron Yellow",
        "Gallstone Yellow",
        "Honey Yellow",
        "Straw Yellow",
        "Wine Yellow",
        "Sienna Yellow",
        "Ochre Yellow",
        "Cream Yellow",
        "Dutch Orange",
        "Buff Orange",
        "Orpiment Orange",
        "Brownish Orange",
        "Reddish Orange",
        "Deep Reddish Orange",
        "Tile Red",
        "Hyacinth Red",
        "Scarlet Red",
        "Vermilion Red",
        "Aurora Red",
        "Arterial Blood Red",
        "Flesh Red",
        "Rose Red",
        "Peach Blossom Red",
        "Carmine Red",
        "Lake Red",
        "Crimson Red",
        "Purplish Red",
        "Cochineal Red",
        "Veinous Blood Red",
        "Brownish Purple Red",
        "Chocolate Red",
        "Brownish Red",
        "Deep Orange-coloured Brown",
        "Deep Reddish Brown",
        "Umber Brown",
        "Chesnut Brown",
        "Yellowish Brown",
        "Wood Brown",
        "Liver Brown",
        "Hair Brown",
        "Broccoli Brown",
        "Clove Brown",
        "Blackish Brown",
    };
}

/// <summary>The 110 colours of Werner's Nomenclature of Colours (<see cref="WernerPalette"/>).</summary>
public sealed class WernerQuantizer : PaletteQuantizer
{
    /// <summary>A quantiser onto the Werner palette.</summary>
    public WernerQuantizer()
        : base(WernerPalette.Colors)
    {
    }
}

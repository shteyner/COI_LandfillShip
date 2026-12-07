using System.Linq;
using Mafi;
using Mafi.Core.Entities.Static.Layout;

namespace LandfillShip;

/// <summary>
/// Layout strings of the landfill depot and its single yard module. The depot keeps the vanilla Cargo depot (8)
/// pier and fuel section; instead of eight 5-row module slots it has one 40-row slot filled by the yard: the eight
/// Loose module (M) bodies merged, plus one row past the far end of the pier for the feeder pad, with the feeder's
/// four loose conveyor inputs in the row beyond. Shared with tools/depot-layout-check.
/// </summary>
public static class LandfillDepotLayout {
    /// <summary>Vanilla CargoDepotsData.MODULE_ORIGIN.</summary>
    public static readonly RelTile2i ModuleOrigin = new RelTile2i(PierRow.Length / 3 - 1, 13);
    public const int VanillaSlotWidth = 5, VanillaSlotLength = 9, VanillaSlots = 8;
    public const int YardSlotWidth = VanillaSlotWidth * VanillaSlots;

    private const string PierRow = "~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~4!{4!{4!{4!{4!{4!{4!{4!{4!{4!{4!{4!{4!{4!(4)(4)   ";
    private const string FuelPortRow = "~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~~4!{4!{4!{4!{4!{4!{4!{4!{4!{4!{4!{4!{4!{4!(4)(4)<@A";

    public static EntityLayoutParams CreateDepotParams() =>
        new EntityLayoutParams(x => x.Constraint == LayoutTileConstraint.None || x.Constraint.HasAnyConstraints(LayoutTileConstraint.Ocean), new[] {
            new CustomLayoutToken("~0!", (p, h) => new LayoutTokenSpec(-10, h, LayoutTileConstraint.Ocean)),
            new CustomLayoutToken("{0!", (p, h) => new LayoutTokenSpec(-10, h, LayoutTileConstraint.None, null, null, 0)),
            new CustomLayoutToken("~~~", (p, h) => new LayoutTokenSpec(-12, -10, LayoutTileConstraint.Ocean)),
        });

    /// <summary>ShipyardData.CreatePadding.</summary>
    private static string[] Padding(int size, bool reversed) {
        var rows = new string[size];
        for (int i = 0; i < size; i++) {
            int n = reversed ? size - i : i + 1;
            if (n <= 3) n = 0;
            rows[i] = string.Concat(Enumerable.Repeat("~~~", n)) + string.Concat(Enumerable.Repeat("   ", size - n)) + new string(' ', 51);
        }
        return rows;
    }

    /// <summary>Vanilla Cargo depot (8) rows: ocean padding, 40 pier rows, 5 fuel rows, padding.</summary>
    public static string[] VanillaDepotRows() =>
        Padding(16, false)
            .Concat(Enumerable.Repeat(PierRow, 40))
            .Concat(Enumerable.Repeat(PierRow, 2)).Concat(new[] { FuelPortRow }).Concat(Enumerable.Repeat(PierRow, 2))
            .Concat(Padding(16, true))
            .ToArray();

    /// <summary>The landfill depot keeps the vanilla footprint.</summary>
    public static string[] DepotRows() => VanillaDepotRows();

    public static readonly string[] VanillaLooseT2Rows = {
        "[4][4][4][4][4][4][4][4][5][4]   ",
        "[4][4][4][4][4][4][4][4][6][5]+~X",
        "[4][4][4][4][4][4][4][4][6][6]   ",
        "[4][4][4][4][4][4][4][4][6][5]+~Y",
        "[4][4][4][4][4][4][4][4][5][4]   ",
    };

    private const string YardWall = "[7]", YardFeeder = "[9]";
    /// <summary>Yard columns (0 = next to the pier) under the feeder column and its 4 inputs.</summary>
    public static readonly int[] FeederInputColumns = { 1, 3, 6, 8 };
    public const int FeederColumnA = 4, FeederColumnB = 5;

    /// <summary>
    /// Yard rows, first row = far end of the pier: the feeder inputs, the feeder pad row, then 40 rows of the
    /// merged storage (10 columns each, plus the empty former port column).
    /// </summary>
    public static string[] YardRows() {
        string Row(System.Func<int, string> cell) => string.Concat(Enumerable.Range(0, 11).Select(cell));
        string ports = Row(c => {
            int k = System.Array.IndexOf(FeederInputColumns, c);
            return k < 0 ? "   " : "+~" + (char)('A' + k);
        });
        string pad = Row(c => c >= 10 ? "   " : (c == FeederColumnA || c == FeederColumnB ? YardFeeder : YardWall));
        string first = pad;
        string body = Row(c => c >= 10 ? "   " : YardWall);
        return new[] { ports, pad, first }.Concat(Enumerable.Repeat(body, YardSlotWidth - 1)).ToArray();
    }
}

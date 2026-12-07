using Mafi.Localization;

namespace LandfillShip;

/// <summary>
/// Every player-visible string of the mod. IDs carry the mod ID prefix ('LandfillShip.'), which the game
/// requires for mod translations; the translations ship in the mod's Translations/&lt;language&gt;.json files.
/// </summary>
internal static class LandfillStrings {
    private const string P = "LandfillShip.";

    // ---- prototypes ------------------------------------------------------------------------------------------
    public static readonly LocStr ShipName = Loc.Str(P + "Ship__name", "Landfill ship T4", "name of a cargo ship that dumps loose material into the ocean to create new land");
    public static readonly LocStr ShipDesc = Loc.Str(P + "Ship__desc",
        "Dredger that carries mixed mined material from its landfill depot and dumps it at ocean dumping designations along the coast, creating new land.",
        "short description of the landfill ship");
    public static readonly LocStr HoldName = Loc.Str(P + "Hold__name", "Landfill hold", "name of the single cargo hold of the landfill ship");
    public static readonly LocStr HoldDesc = Loc.Str(P + "Hold__desc", "Single open hold of the landfill ship.", "short description of the landfill ship hold");
    public static readonly LocStr DepotName = Loc.Str(P + "Depot__name", "Landfill depot (8)", "name of a cargo depot with 8 slots that serves the landfill ship");
    public static readonly LocStr DepotDesc = Loc.Str(P + "Depot__desc",
        "Dedicated depot of the landfill ship. Its open yard accepts any mined loose material as mixed mined material, and a stacker tower on the pier loads it into the ship.",
        "short description of the landfill depot");
    public static readonly LocStr YardName = Loc.Str(P + "Yard__name", "Landfill yard", "name of the open storage yard of the landfill depot");
    public static readonly LocStr YardDesc = Loc.Str(P + "Yard__desc",
        "Open storage yard of the landfill depot, fed by the discharge boom at its far end.",
        "short description of the landfill yard");

    // ---- ship inspector --------------------------------------------------------------------------------------
    public static readonly LocStr RouteTitle = Loc.Str(P + "RouteTitle", "Landfill dumping route", "title of a panel in the landfill ship inspector");
    public static readonly LocStr AllTowers = Loc.Str(P + "AllTowers", "All towers", "dropdown option: the ship may work in the areas of all mine control towers");
    public static readonly LocStr ZoneNone = Loc.Str(P + "ZoneNone", "Coastline route: waiting for an eligible ocean zone", "route state of the landfill ship");
    public static readonly LocStr2 Zone = Loc.Str2(P + "Zone", "Coastline zone: ({0}, {1})", "current dumping zone of the landfill ship, {0} and {1} are map coordinates");

    // ---- ship status -----------------------------------------------------------------------------------------
    public static readonly LocStr DepartOnlyFull = Loc.Str(P + "DepartOnlyFull", "Landfill ships depart only at full cargo capacity.", "tooltip of the disabled early departure button");
    public static readonly LocStr2 Loading = Loc.Str2(P + "Loading", "Loading mixed material: {0}/{1}", "ship status, {0} is the loaded quantity, {1} the capacity");
    public static readonly LocStr NeedDesignation = Loc.Str(P + "NeedDesignation", "Create an eligible ocean dumping designation.", "ship status");
    public static readonly LocStr WaitingRetry = Loc.Str(P + "WaitingRetry", "Waiting before another navigation attempt.", "ship status");
    public static readonly LocStr Preparing = Loc.Str(P + "Preparing", "Preparing for a coastline dumping journey.", "ship status");
    public static readonly LocStr1 SailingTo = Loc.Str1(P + "SailingTo", "Sailing to {0}", "ship status, {0} is the zone text, e.g. 'Coastline zone: (10, 20)'");
    public static readonly LocStr2 Dumping = Loc.Str2(P + "Dumping", "Dumping along the shore at {0}/s; cargo remaining: {1}", "ship status, {0} is the quantity per second, {1} the remaining cargo");
    public static readonly LocStr Stopped = Loc.Str(P + "Stopped", "Stopped: could not reach a position to dump from (reload the save to retry).", "ship status");

    // ---- ship warnings ---------------------------------------------------------------------------------------
    public static readonly LocStr DieselEmpty = Loc.Str(P + "DieselEmpty", "Diesel exhausted; returning to the landfill depot for refuelling.", "ship warning");
    public static readonly LocStr2 DieselLow = Loc.Str2(P + "DieselLow", "Low Diesel reserve ({0}/{1}); returning to the landfill depot for refuelling.", "ship warning, {0} is the fuel quantity, {1} the tank capacity");
    public static readonly LocStr1 ZoneReservedBy = Loc.Str1(P + "ZoneReservedBy", "Selected zone is already reserved by landfill ship #{0}; choosing another zone.", "ship warning, {0} is the number of the other ship");
    public static readonly LocStr NoFreeZone = Loc.Str(P + "NoFreeZone", "No eligible unreserved ocean dumping zone; waiting before another route search.", "ship warning");
    public static readonly LocStr2 RoutePassDone = Loc.Str2(P + "RoutePassDone", "Route pass complete at zone ({0}, {1}); waiting for the next eligible unreserved alongshore or seaward zone.", "ship warning, {0} and {1} are map coordinates");
    public static readonly LocStr ZoneTaken = Loc.Str(P + "ZoneTaken", "Another landfill ship reserved the selected zone; choosing another route shortly.", "ship warning");
    public static readonly LocStr NoWork = Loc.Str(P + "NoWork", "No eligible dumping work; waiting at the landfill depot.", "ship warning");
    public static readonly LocStr3 DumpingPaused = Loc.Str3(P + "DumpingPaused", "Dumping paused at zone ({0}, {1}): {2}; trying the next zone.", "ship warning, {0} and {1} are map coordinates, {2} technical details on the terrain heights");
}

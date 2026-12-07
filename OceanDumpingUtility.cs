using System;
using Mafi;
using Mafi.Core.Buildings.Mine;
using Mafi.Core.Products;
using Mafi.Core.Terrain;
using Mafi.Core.Terrain.Designation;

namespace LandfillShip;

internal static class OceanDumpingUtility {
    private const int MaxShoreSearchDistance = 64;
    private const int ZoneSize = 4;
    private const int DumpGridSize = ZoneSize + 1;
    private const int RequiredFullTilesPerZone = DumpGridSize * DumpGridSize;
    private const int RequiredTargetTilesPerZone = 5;
    private static readonly ThicknessTilesF DumpingHeightTolerance =
        new ThicknessTilesF(Fix32.FromFraction(0, 1));

    internal struct ShoreCross {
        // Direction order is north, east, south, west.
        public int[] Chunks;
        public int[] Tiles;
        public RelTile2i SeawardStep;
        public int NormalChunkScore;
        public int NormalTileScore;
        public bool HasUnambiguousShore;

        public string NormalAxis => SeawardStep.X != 0 ? "X" : "Y";
    }

    public static ShoreCross AnalyzeShoreCross(TerrainManager terrain, Tile2i origin) {
        var result = new ShoreCross {
            Chunks = new int[4],
            Tiles = new int[4],
            SeawardStep = default
        };
        RelTile2i[] directions = {
            new RelTile2i(0, 1), new RelTile2i(1, 0),
            new RelTile2i(0, -1), new RelTile2i(-1, 0)
        };
        for (int direction = 0; direction < directions.Length; direction++) {
            for (int distance = 1; distance <= 4; distance++) {
                Tile2i chunkOrigin = origin + Scale(directions[direction], ZoneSize * distance);
                int aboveWater = countAboveWaterTiles(terrain, chunkOrigin);
                result.Tiles[direction] += aboveWater;
                if (aboveWater > ZoneSize * ZoneSize / 2) {
                    result.Chunks[direction]++;
                }
            }
        }

        int horizontalChunks = result.Chunks[1] + result.Chunks[3];
        int verticalChunks = result.Chunks[0] + result.Chunks[2];
        int horizontalTiles = result.Tiles[1] + result.Tiles[3];
        int verticalTiles = result.Tiles[0] + result.Tiles[2];
        bool horizontalNormal = horizontalChunks > verticalChunks
            || (horizontalChunks == verticalChunks && horizontalTiles >= verticalTiles);
        result.NormalChunkScore = horizontalNormal ? horizontalChunks : verticalChunks;
        result.NormalTileScore = horizontalNormal ? horizontalTiles : verticalTiles;
        if (result.NormalChunkScore == 0
            || (horizontalChunks == verticalChunks && horizontalTiles == verticalTiles)) {
            return result;
        }

        if (horizontalNormal) {
            int landSide = compareLandSides(
                result.Chunks[3], result.Chunks[1], result.Tiles[3], result.Tiles[1]);
            if (landSide == 0) {
                return result;
            }
            // Positive landSide means west has more land, so the sea is east.
            result.SeawardStep = new RelTile2i(landSide > 0 ? 1 : -1, 0);
        } else {
            int landSide = compareLandSides(
                result.Chunks[2], result.Chunks[0], result.Tiles[2], result.Tiles[0]);
            if (landSide == 0) {
                return result;
            }
            // Positive landSide means south has more land, so the sea is north.
            result.SeawardStep = new RelTile2i(0, landSide > 0 ? 1 : -1);
        }
        result.HasUnambiguousShore = true;
        return result;
    }

    private static int compareLandSides(int firstChunks, int secondChunks, int firstTiles, int secondTiles) {
        if (firstChunks != secondChunks) {
            return firstChunks > secondChunks ? 1 : -1;
        }
        if (firstTiles != secondTiles) {
            return firstTiles > secondTiles ? 1 : -1;
        }
        return 0;
    }

    private static int countAboveWaterTiles(TerrainManager terrain, Tile2i origin) {
        int result = 0;
        for (int y = 0; y < ZoneSize; y++) {
            for (int x = 0; x < ZoneSize; x++) {
                Tile2i tile = origin + new RelTile2i(x, y);
                if (terrain.IsValidCoord(tile) && !terrain.IsOcean(tile)) {
                    result++;
                }
            }
        }
        return result;
    }

    private static int getInlandSupport(ShoreCross cross) {
        if (cross.SeawardStep.X > 0) {
            return cross.Chunks[3];
        }
        if (cross.SeawardStep.X < 0) {
            return cross.Chunks[1];
        }
        return cross.SeawardStep.Y > 0 ? cross.Chunks[2] : cross.Chunks[0];
    }

    private static int getContinuationLength(
        ITerrainDumpingManager dumpingManager,
        TerrainManager terrainManager,
        Tile2i origin,
        RelTile2i step,
        RelTile2i expectedSeawardStep,
        out TerrainDesignation second,
        out int secondInlandSupport,
        Func<TerrainDesignation, bool> zoneFilter = null) {
        second = null;
        secondInlandSupport = 0;
        int length = 0;
        Tile2i current = origin;
        for (int distance = 1; distance <= 4; distance++) {
            current += step;
            TerrainDesignation candidate = FindUsableAtOrigin(
                dumpingManager, terrainManager, current, zoneFilter);
            if (candidate == null) {
                break;
            }
            if (distance == 1) {
                ShoreCross candidateCross = AnalyzeShoreCross(terrainManager, current);
                if (!candidateCross.HasUnambiguousShore
                    || candidateCross.SeawardStep != expectedSeawardStep) {
                    break;
                }
                second = candidate;
                secondInlandSupport = getInlandSupport(candidateCross);
            }
            length++;
        }
        return second == null ? 0 : length;
    }

    public static TerrainDesignation FindRouteStart(
        ITerrainDumpingManager dumpingManager,
        TerrainManager terrainManager,
        Tile2f shipPosition,
        MineTower priorityTower,
        out int routeDirection,
        out RelTile2i seawardStep,
        Func<TerrainDesignation, bool> zoneFilter = null) {
        TerrainDesignation best = null;
        int bestNormalChunkScore = -1;
        int bestNormalTileScore = -1;
        int bestContinuation = -1;
        int bestSupport = -1;
        int bestPriority = int.MaxValue;
        int bestShoreDistance = int.MaxValue;
        Fix64 bestShipDistance = Fix64.MaxValue;
        routeDirection = 1;
        seawardStep = default;

        foreach (TerrainDesignation designation in dumpingManager.DumpingDesignations) {
            if (!IsUsable(terrainManager, designation)
                || (zoneFilter != null && !zoneFilter(designation))) {
                continue;
            }
            ShoreCross cross = AnalyzeShoreCross(terrainManager, designation.OriginTileCoord);
            if (!cross.HasUnambiguousShore) {
                continue;
            }

            int shoreDistance = GetDistanceToShore(terrainManager, designation.OriginTileCoord);
            if (shoreDistance > MaxShoreSearchDistance) {
                continue;
            }
            int priority = priorityTower == null || designation.IsManagedByTower(priorityTower) ? 0 : 1;
            Fix64 shipDistance = shipPosition.DistanceSqrTo(
                GetDesignationCenter(designation).CenterTile2f);
            RelTile2i alongshoreBase = GetAlongshoreStep(cross.SeawardStep, 1);

            for (int side = -1; side <= 1; side += 2) {
                RelTile2i step = Scale(alongshoreBase, side * ZoneSize);
                int continuation = getContinuationLength(
                    dumpingManager,
                    terrainManager,
                    designation.OriginTileCoord,
                    step,
                    cross.SeawardStep,
                    out TerrainDesignation second,
                    out int support,
                    zoneFilter);
                if (second == null) {
                    continue;
                }
                Fix64 secondShipDistance = shipPosition.DistanceSqrTo(
                    GetDesignationCenter(second).CenterTile2f);

                if (best == null
                    || cross.NormalChunkScore > bestNormalChunkScore
                    || (cross.NormalChunkScore == bestNormalChunkScore && priority < bestPriority)
                    || (cross.NormalChunkScore == bestNormalChunkScore && priority == bestPriority
                        && continuation > bestContinuation)
                    || (cross.NormalChunkScore == bestNormalChunkScore && priority == bestPriority
                        && continuation == bestContinuation && support > bestSupport)
                    || (cross.NormalChunkScore == bestNormalChunkScore && priority == bestPriority
                        && continuation == bestContinuation && support == bestSupport
                        && cross.NormalTileScore > bestNormalTileScore)
                    || (cross.NormalChunkScore == bestNormalChunkScore && priority == bestPriority
                        && continuation == bestContinuation && support == bestSupport
                        && cross.NormalTileScore == bestNormalTileScore && shoreDistance < bestShoreDistance)
                    || (cross.NormalChunkScore == bestNormalChunkScore && priority == bestPriority
                        && continuation == bestContinuation && support == bestSupport
                        && cross.NormalTileScore == bestNormalTileScore && shoreDistance == bestShoreDistance
                        && secondShipDistance < bestShipDistance)) {
                    best = designation;
                    bestNormalChunkScore = cross.NormalChunkScore;
                    bestNormalTileScore = cross.NormalTileScore;
                    bestContinuation = continuation;
                    bestSupport = support;
                    bestPriority = priority;
                    bestShoreDistance = shoreDistance;
                    bestShipDistance = secondShipDistance;
                    routeDirection = side;
                    seawardStep = cross.SeawardStep;
                }
            }
        }
        return best;
    }

    /// <summary>
    /// Fallback when no zone touches land (no shore route can start): the nearest usable zone to
    /// <paramref name="from"/>, preferring zones of the priority tower. Used repeatedly from the last
    /// zone, this fills open-sea blocks neighbour by neighbour.
    /// </summary>
    public static TerrainDesignation FindOpenSeaZone(
        ITerrainDumpingManager dumpingManager,
        TerrainManager terrainManager,
        Tile2f from,
        MineTower priorityTower,
        Func<TerrainDesignation, bool> zoneFilter = null) {
        TerrainDesignation best = null;
        int bestPriority = int.MaxValue;
        Fix64 bestDistance = Fix64.MaxValue;
        foreach (TerrainDesignation designation in dumpingManager.DumpingDesignations) {
            if (!IsUsable(terrainManager, designation)
                || (zoneFilter != null && !zoneFilter(designation))) {
                continue;
            }
            int priority = priorityTower == null || designation.IsManagedByTower(priorityTower) ? 0 : 1;
            Fix64 distance = from.DistanceSqrTo(GetDesignationCenter(designation).CenterTile2f);
            if (best == null || priority < bestPriority || (priority == bestPriority && distance < bestDistance)) {
                best = designation;
                bestPriority = priority;
                bestDistance = distance;
            }
        }
        return best;
    }

    public static TerrainDesignation FindSettlementRepairZone(
        ITerrainDumpingManager dumpingManager,
        TerrainManager terrainManager,
        TerrainDesignation current,
        int routeDirection,
        RelTile2i seawardStep,
        Func<TerrainDesignation, bool> zoneFilter = null) {
        if (current == null) {
            return null;
        }

        Tile2i origin = current.OriginTileCoord;
        RelTile2i alongshoreStep = GetAlongshoreStep(seawardStep, routeDirection);
        TerrainDesignation repair = FindSettledWorkAtOrigin(
            dumpingManager,
            terrainManager,
            origin - Scale(alongshoreStep, ZoneSize),
            zoneFilter);
        if (repair != null) {
            return repair;
        }
        return FindSettledWorkAtOrigin(
            dumpingManager,
            terrainManager,
            origin - Scale(seawardStep, ZoneSize),
            zoneFilter);
    }

    public static TerrainDesignation FindNextRouteZone(
        ITerrainDumpingManager dumpingManager,
        TerrainManager terrainManager,
        TerrainDesignation current,
        ref int routeDirection,
        RelTile2i seawardStep,
        out string routeStep,
        Func<TerrainDesignation, bool> zoneFilter = null) {
        routeStep = "none";
        if (current == null) {
            return null;
        }

        Tile2i candidateOrigin = current.OriginTileCoord;
        RelTile2i alongshoreStep = GetAlongshoreStep(seawardStep, routeDirection);
        for (int i = 0; i < 256; i++) {
            candidateOrigin += Scale(alongshoreStep, ZoneSize);
            TerrainDesignation candidate = FindEligibleAtOrigin(dumpingManager, candidateOrigin);
            if (candidate == null) {
                break;
            }
            if (HasUsefulDumpingWork(terrainManager, candidate)) {
                if (zoneFilter != null && !zoneFilter(candidate)) {
                    routeStep = "reserved-alongshore";
                    break;
                }
                routeStep = "alongshore";
                return candidate;
            }
        }

        TerrainDesignation next = FindUsableAtOrigin(
            dumpingManager,
            terrainManager,
            current.OriginTileCoord + Scale(seawardStep, ZoneSize),
            zoneFilter);
        if (next != null) {
            ShoreCross nextCross = AnalyzeShoreCross(terrainManager, next.OriginTileCoord);
            if (!nextCross.HasUnambiguousShore || nextCross.SeawardStep != seawardStep) {
                return null;
            }
            routeDirection = -routeDirection;
            routeStep = "seaward";
        }
        return next;
    }

    private static Tile2i findRowEnd(
        ITerrainDumpingManager dumpingManager,
        TerrainManager terrainManager,
        Tile2i origin,
        RelTile2i step) {
        Tile2i result = origin;
        for (int i = 0; i < 256; i++) {
            Tile2i next = result + step;
            if (FindUsableAtOrigin(dumpingManager, terrainManager, next) == null) {
                break;
            }
            result = next;
        }
        return result;
    }

    private static int getRowPriority(
        ITerrainDumpingManager dumpingManager,
        TerrainManager terrainManager,
        Tile2i minusEnd,
        Tile2i plusEnd,
        RelTile2i alongshoreStep,
        MineTower priorityTower) {
        if (priorityTower == null) {
            return 0;
        }
        Tile2i current = minusEnd;
        for (int i = 0; i < 256; i++) {
            TerrainDesignation designation = FindUsableAtOrigin(
                dumpingManager, terrainManager, current);
            if (designation != null && designation.IsManagedByTower(priorityTower)) {
                return 0;
            }
            if (current == plusEnd) {
                break;
            }
            current += Scale(alongshoreStep, ZoneSize);
        }
        return 1;
    }

    private static RelTile2i GetAlongshoreStep(RelTile2i seawardStep, int direction) {
        return seawardStep.X != 0
            ? new RelTile2i(0, direction)
            : new RelTile2i(direction, 0);
    }

    private static RelTile2i Scale(RelTile2i value, int multiplier) {
        return new RelTile2i(value.X * multiplier, value.Y * multiplier);
    }

    private static TerrainDesignation FindEligibleAtOrigin(
        ITerrainDumpingManager dumpingManager,
        Tile2i origin) {
        foreach (TerrainDesignation designation in dumpingManager.DumpingDesignations) {
            if (designation.OriginTileCoord == origin && IsEligible(designation)) {
                return designation;
            }
        }
        return null;
    }

    private static TerrainDesignation FindSettledWorkAtOrigin(
        ITerrainDumpingManager dumpingManager,
        TerrainManager terrainManager,
        Tile2i origin,
        Func<TerrainDesignation, bool> zoneFilter = null) {
        TerrainDesignation designation = FindEligibleAtOrigin(dumpingManager, origin);
        return designation != null
            && HasUsefulDumpingWork(terrainManager, designation)
            && (zoneFilter == null || zoneFilter(designation))
            ? designation
            : null;
    }

    private static TerrainDesignation FindUsableAtOrigin(
        ITerrainDumpingManager dumpingManager,
        TerrainManager terrainManager,
        Tile2i origin,
        Func<TerrainDesignation, bool> zoneFilter = null) {
        foreach (TerrainDesignation designation in dumpingManager.DumpingDesignations) {
            if (designation.OriginTileCoord == origin
                && IsUsable(terrainManager, designation)
                && (zoneFilter == null || zoneFilter(designation))) {
                return designation;
            }
        }
        return null;
    }

    private static bool IsUsable(TerrainManager terrain, TerrainDesignation designation) {
        // Partial dumping can make IsInOcean false while the base layer is still
        // incomplete. Such zones must remain eligible for further work and repair.
        return IsEligible(designation) && HasUsefulDumpingWork(terrain, designation);
    }

    public static bool IsEligible(TerrainDesignation designation) {
        // Completion is evaluated from actual heights, independently of vanilla's
        // fulfilled flag. Partially filled upper layers remain eligible for repair.
        return designation != null && !designation.IsDestroyed;
    }

    public static bool HasUsefulDumpingWork(TerrainManager terrain, TerrainDesignation designation) {
        return designation != null && !IsZoneComplete(terrain, designation);
    }

    public static bool IsZoneComplete(TerrainManager terrain, TerrainDesignation designation) {
        return GetFullTileCount(terrain, designation) >= RequiredFullTilesPerZone
            && GetTargetTileCount(terrain, designation) >= RequiredTargetTilesPerZone;
    }

    public static int GetFullTileCount(TerrainManager terrain, TerrainDesignation designation) {
        int result = 0;
        Tile2i origin = designation.OriginTileCoord;
        for (int y = 0; y < DumpGridSize; y++) {
            for (int x = 0; x < DumpGridSize; x++) {
                Tile2i tile = origin + new RelTile2i(x, y);
                if (!terrain.IsValidCoord(tile)) {
                    continue;
                }
                HeightTilesF requiredBase = designation.GetTargetHeightAt(tile) - ThicknessTilesF.One;
                if (requiredBase - terrain.GetHeight(tile) <= DumpingHeightTolerance) {
                    result++;
                }
            }
        }
        return result;
    }

    public static int GetTargetTileCount(TerrainManager terrain, TerrainDesignation designation) {
        int result = 0;
        Tile2i origin = designation.OriginTileCoord;
        for (int y = 0; y < DumpGridSize; y++) {
            for (int x = 0; x < DumpGridSize; x++) {
                Tile2i tile = origin + new RelTile2i(x, y);
                if (!terrain.IsValidCoord(tile)) {
                    continue;
                }
                HeightTilesF height = terrain.GetHeight(tile);
                HeightTilesF target = designation.GetTargetHeightAt(tile);
                if (target - height <= DumpingHeightTolerance
                    && height - target <= DumpingHeightTolerance) {
                    result++;
                }
            }
        }
        return result;
    }

    public static Tile2i GetDesignationCenter(TerrainDesignation designation) {
        return designation.OriginTileCoord + new RelTile2i(2, 2);
    }

    /// <summary>
    /// Fills all 25 height vertices to one layer below their individual targets,
    /// then brings five vertices to the exact targets. Other upper-layer vertices
    /// may stay partial. The provider rechecks both counts after settling.
    /// </summary>
    public static bool TryDumpBatch(
        TerrainManager terrainManager,
        TerrainDesignation designation,
        TerrainMaterialProto material,
        ref Quantity remainingMaterial,
        Quantity maxQuantity,
        out Tile2i dumpedCoord,
        out HeightTilesF beforeHeight,
        out HeightTilesF afterHeight,
        out HeightTilesF targetHeight,
        out Quantity consumed,
        out int tilesAffected,
        out string failureReason) {

        dumpedCoord = default;
        beforeHeight = default;
        afterHeight = default;
        targetHeight = default;
        consumed = Quantity.Zero;
        tilesAffected = 0;
        failureReason = null;
        Quantity remainingBatch = maxQuantity;

        for (int iteration = 0; iteration < 256; iteration++) {
            int fullBaseCount = GetFullTileCount(terrainManager, designation);
            int fullTargetCount = GetTargetTileCount(terrainManager, designation);
            if (remainingBatch.IsNotPositive || remainingMaterial.IsNotPositive
                || (fullBaseCount >= RequiredFullTilesPerZone
                    && fullTargetCount >= RequiredTargetTilesPerZone)) {
                break;
            }

            Tile2i origin = designation.OriginTileCoord;
            Tile2iAndIndex selectedTile = default;
            HeightTilesF selectedHeight = default;
            HeightTilesF selectedTarget = default;
            Tile2i selectedCoord = default;
            int selectedShoreDistance = int.MaxValue;
            bool found = false;

            for (int y = 0; y < DumpGridSize; y++) {
                for (int x = 0; x < DumpGridSize; x++) {
                    Tile2i tile = origin + new RelTile2i(x, y);
                    if (!terrainManager.IsValidCoord(tile)) {
                        continue;
                    }

                    Tile2iAndIndex tileAndIndex = terrainManager.ExtendTileIndex(tile);
                    HeightTilesF height = terrainManager.GetHeight(tileAndIndex.Index);
                    HeightTilesF designatedTarget = designation.GetTargetHeightAt(tile);
                    HeightTilesF requiredBase = designatedTarget - ThicknessTilesF.One;
                    HeightTilesF target = requiredBase;
                    if (requiredBase - height <= DumpingHeightTolerance) {
                        if (fullBaseCount < RequiredFullTilesPerZone
                            || fullTargetCount >= RequiredTargetTilesPerZone
                            || designatedTarget - height <= DumpingHeightTolerance) {
                            continue;
                        }
                        target = designatedTarget;
                    }

                    // Shore-near vertices first; in the open sea (no shore within the search
                    // distance) every vertex is still dumpable, ordered by height.
                    int shoreDistance = Math.Min(GetDistanceToShore(terrainManager, tile), MaxShoreSearchDistance + 1);
                    if (!found
                        || shoreDistance < selectedShoreDistance
                        || (shoreDistance == selectedShoreDistance && height > selectedHeight)) {
                        found = true;
                        selectedCoord = tile;
                        selectedTile = tileAndIndex;
                        selectedHeight = height;
                        selectedTarget = target;
                        selectedShoreDistance = shoreDistance;
                    }
                }
            }

            if (!found) {
                failureReason = $"no dumpable vertex (base {fullBaseCount}/{RequiredFullTilesPerZone}, " +
                    $"target {fullTargetCount}/{RequiredTargetTilesPerZone})";
                break;
            }

            Quantity quantityLimit = remainingMaterial.Min(remainingBatch);
            ThicknessTilesF thickness = (selectedTarget - selectedHeight)
                .Min(material.QuantityToThickness(quantityLimit));
            if (thickness.IsNotPositive) {
                failureReason = "non-positive dumping thickness";
                break;
            }

            Quantity dumped = material.ThicknessToQuantityRounded(thickness).Min(quantityLimit);
            if (dumped.IsNotPositive) {
                // A positive top-off thinner than half a cargo unit rounds to zero.
                // Charge one unit while keeping thickness capped to the exact target.
                dumped = Quantity.One.Min(quantityLimit);
            }

            terrainManager.DumpMaterial(selectedTile, new TerrainMaterialThicknessSlim(material, thickness));
            remainingMaterial -= dumped;
            remainingBatch -= dumped;
            consumed += dumped;
            dumpedCoord = selectedCoord;
            beforeHeight = selectedHeight;
            afterHeight = terrainManager.GetHeight(selectedTile.Index);
            targetHeight = selectedTarget;
            tilesAffected++;
        }

        return tilesAffected > 0;
    }

    private static int GetDistanceToShore(TerrainManager terrain, TerrainDesignation designation) {
        return GetDistanceToShore(terrain, designation.OriginTileCoord);
    }

    private static RelTile2i GetSeawardStep(TerrainManager terrain, Tile2i tile) {
        Tile2i center = tile + new RelTile2i(2, 2);
        for (int distance = 0; distance <= MaxShoreSearchDistance; distance++) {
            int minX = -distance;
            int maxX = ZoneSize - 1 + distance;
            int minY = -distance;
            int maxY = ZoneSize - 1 + distance;
            for (int y = minY; y <= maxY; y++) {
                for (int x = minX; x <= maxX; x++) {
                    if (distance > 0 && x != minX && x != maxX && y != minY && y != maxY) {
                        continue;
                    }
                    if (x >= 0 && x < ZoneSize && y >= 0 && y < ZoneSize) {
                        continue;
                    }
                    Tile2i candidate = tile + new RelTile2i(x, y);
                    if (terrain.IsValidCoord(candidate) && !terrain.IsOcean(candidate)) {
                        int dx = candidate.X - center.X;
                        int dy = candidate.Y - center.Y;
                        if (dx * dx > dy * dy) {
                            return new RelTile2i(dx > 0 ? -1 : 1, 0);
                        }
                        return new RelTile2i(0, dy > 0 ? -1 : 1);
                    }
                }
            }
        }
        return new RelTile2i(0, 1);
    }

    private static int GetDistanceToShore(TerrainManager terrain, Tile2i tile) {
        for (int distance = 0; distance <= MaxShoreSearchDistance; distance++) {
            int minX = -distance;
            int maxX = ZoneSize - 1 + distance;
            int minY = -distance;
            int maxY = ZoneSize - 1 + distance;
            for (int y = minY; y <= maxY; y++) {
                for (int x = minX; x <= maxX; x++) {
                    if (distance > 0 && x != minX && x != maxX && y != minY && y != maxY) {
                        continue;
                    }
                    Tile2i candidate = tile + new RelTile2i(x, y);
                    if (terrain.IsValidCoord(candidate) && !terrain.IsOcean(candidate)) {
                        return distance;
                    }
                }
            }
        }
        return int.MaxValue;
    }
}

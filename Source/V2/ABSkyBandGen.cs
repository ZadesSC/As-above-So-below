using System;
using System.Collections.Generic;
using RimWorld;
using UnityEngine;
using Verse;
using Verse.Noise;

namespace AsAboveSoBelow
{
    /// <summary>
    /// V2 sky-band terrain: a real mountain, not a flat projection.
    ///
    /// Ports V1's GenStep_ABSkyTerrain classification onto a band rect. The mass is
    /// projected from the band directly below (same Map, so one subtraction instead of a
    /// cross-map lookup plus a sync mirror), then classified:
    ///
    ///   solid      = rockish cells (mineable edifice below, or thick natural roof
    ///                below) that are 8-way CONNECTED to a thick-natural-roof seed -
    ///                see pass 1 for why raw rockish alone is not the mass
    ///   edgeDist   = 8-way BFS distance out of the mass
    ///   meadow field (one low-frequency Perlin) decides rock vs open per cell:
    ///     open  -> KindPlateau (walkable mountain top), except the outermost ring which
    ///              stays KindLedge so the rock face below still renders
    ///     rock  -> KindLedge within a wandering terrace width, KindWall behind it
    ///
    /// THE LEDGE RING. A plateau cell needs edgeDist >= 2 and a wall cell needs edgeDist
    /// greater than TerraceWidth(), which is at least 1. So when Classify returns, at least
    /// one ledge cell lies between every plateau or wall cell and any non-mass cell inside
    /// the band rect. Ledge cells are AB_MountainTop, and the cap renderer draws the rim lip
    /// and cliff face on them.
    ///
    /// Only Classify guarantees this; nothing later enforces it:
    ///   - edgeDist is measured inside the band rect, so a plateau or wall cell can sit on
    ///     the rect's first or last row, next to the gutter;
    ///   - band dressing painted biome patch terrain over ledge cells until
    ///     ABBandScope.AllowTerrainWrite and ABBandBiomeTerrain.PaintBand began refusing
    ///     writes over AB_MountainTop and rooftops (#88);
    ///   - in play, mining, laid floors and ABSkySync can still change rim cells.
    ///
    /// Outside the mass, the roof below takes precedence. Unroofed cells use
    /// the same edifice rule as live sky sync.
    /// </summary>
    internal static class ABSkyBandGen
    {
        private const byte KindOutside = 0;
        private const byte KindLedge = 1;
        private const byte KindWall = 2;
        private const byte KindPlateau = 3;

        private const float MeadowCutoffDefault = 0.62f;

        internal static void Generate(Map map, ABBandMap bands, int band, List<ThingDef> rocks, List<Perlin> noises)
        {
            CellRect cellRect = bands.RectOfBand(band);
            int width = cellRect.Width;
            int height = cellRect.Height;
            int num = width * height;
            int slot = bands.Slot;
            TerrainGrid terrainGrid = map.terrainGrid;
            RoofGrid roofGrid = map.roofGrid;
            bool[] array = new bool[num];
            bool[] array2 = new bool[num];
            bool[] array3 = new bool[num];
            bool flag = false;
            Queue<int> queue = new Queue<int>();
            for (int i = 0; i < height; i++)
            {
                for (int j = 0; j < width; j++)
                {
                    IntVec3 intVec = new IntVec3(cellRect.minX + j, 0, cellRect.minZ + i - slot);
                    if (intVec.InBounds(map))
                    {
                        Building building = map.edificeGrid[intVec];
                        RoofDef roofDef = roofGrid.RoofAt(intVec);
                        bool flag2 = roofDef != null && roofDef.isNatural && roofDef.isThickRoof;
                        int num2 = i * width + j;
                        array[num2] = flag2 || (building?.def.mineable ?? false);
                        if (BuiltBelow(map, intVec, building, roofDef))
                        {
                            array3[num2] = true;
                            flag = true;
                        }

                        if (flag2)
                        {
                            array2[num2] = true;
                            queue.Enqueue(num2);
                        }
                    }
                }
            }

            while (queue.Count > 0)
            {
                int num3 = queue.Dequeue();
                int num4 = num3 % width;
                int num5 = num3 / width;
                for (int k = -1; k <= 1; k++)
                {
                    for (int l = -1; l <= 1; l++)
                    {
                        if (l == 0 && k == 0)
                        {
                            continue;
                        }

                        int num6 = num4 + l;
                        int num7 = num5 + k;
                        if (num6 >= 0 && num6 < width && num7 >= 0 && num7 < height)
                        {
                            int num8 = num7 * width + num6;
                            if (array[num8] && !array2[num8])
                            {
                                array2[num8] = true;
                                queue.Enqueue(num8);
                            }
                        }
                    }
                }
            }

            bool[] array4 = null;
            if (flag && !ABOrbitRules.InVacuum(map))
            {
                bool[] array5 = Dilate(array3, width, height, 1);
                for (int m = 0; m < height; m++)
                {
                    for (int n = 0; n < width; n++)
                    {
                        int num9 = m * width + n;
                        if (!array5[num9])
                        {
                            continue;
                        }

                        IntVec3 intVec2 = new IntVec3(cellRect.minX + n, 0, cellRect.minZ + m - slot);
                        if (intVec2.InBounds(map) && roofGrid.RoofAt(intVec2) != null && PregenRoofOver(map, intVec2))
                        {
                            if (array4 == null)
                            {
                                array4 = new bool[num];
                            }

                            array4[num9] = true;
                            array2[num9] = false;
                        }
                    }
                }
            }

            bool[] noMeadow = (flag ? Dilate(array3, width, height, 2) : null);
            byte[] array6 = Classify(array2, noMeadow, width, height, out var edgeDistOut);
            ABSettings settings = ABMod.Settings;
            float num10 = Mathf.Clamp((settings != null) ? settings.peakSoilFraction : 0.15f, 0f, 0.5f);
            Perlin noise = new Perlin(0.05, 2.0, 0.5, 5, Rand.Range(0, int.MaxValue), QualityMode.Medium);
            Perlin noise2 = new Perlin(0.06, 2.0, 0.5, 4, Rand.Range(0, int.MaxValue), QualityMode.Medium);
            BiomeDef biomeDef = ABBandRocks.BiomeOfBand(map, bands, band);
            TerrainDef terrainDef = ArableTerrainFor(biomeDef ?? map.Biome);
            TerrainDef terrainDef2 = ABBandRocks.GravelFor(map, biomeDef);
            List<IntVec3> walls = new List<IntVec3>();
            List<ThingDef> wallRocks = new List<ThingDef>();
            for (int num11 = 0; num11 < height; num11++)
            {
                for (int num12 = 0; num12 < width; num12++)
                {
                    int num13 = num11 * width + num12;
                    IntVec3 intVec3 = new IntVec3(cellRect.minX + num12, 0, cellRect.minZ + num11);
                    if (!intVec3.InBounds(map))
                    {
                        continue;
                    }

                    roofGrid.SetRoof(intVec3, null);
                    switch (array6[num13])
                    {
                        case 1:
                            terrainGrid.SetTerrain(intVec3, ABRockTops.MountainTopOf(TopRock(map, intVec3, slot, rocks, noises)));
                            continue;
                        case 2:
                        {
                            // A wall cell's top is the wall's own rock.
                            ThingDef def = rocks[ABRockGen.PickIndex(noises, intVec3)];
                            terrainGrid.SetTerrain(intVec3, ABRockTops.MountainTopOf(def));
                            walls.Add(intVec3);
                            wallRocks.Add(def);
                            continue;
                        }

                        case 3:
                        {
                            float num14 = Noise01(noise, intVec3);
                            float num15 = Noise01(noise2, intVec3);
                            TerrainDef terrainDef3;
                            if (!(num14 < 0.22f))
                            {
                                if (num14 < 0.4f)
                                {
                                    terrainDef3 = terrainDef2;
                                }
                                else if (num14 > 1f - num10)
                                {
                                    terrainDef3 = ((num15 > 0.8f) ? (BiomeGroundAt(biomeDef, 0.95f) ?? TerrainDefOf.SoilRich ?? terrainDef) : terrainDef);
                                }
                                else
                                {
                                    terrainDef3 = ((num15 > 0.9f) ? (TerrainDefOf.Mud ?? TerrainDefOf.Soil) : (BiomeGroundAt(biomeDef, 0.6f) ?? TerrainDefOf.Soil));
                                }
                            }
                            else
                            {
                                ThingDef thingDef = rocks[ABRockGen.PickIndex(noises, intVec3)];
                                terrainDef3 = thingDef.building?.naturalTerrain ?? terrainDef2;
                            }

                            terrainGrid.SetTerrain(intVec3, terrainDef3 ?? terrainDef2);
                            continue;
                        }
                    }

                    IntVec3 intVec4 = new IntVec3(intVec3.x, 0, intVec3.z - slot);
                    RoofDef roofDef2 = (intVec4.InBounds(map) ? roofGrid.RoofAt(intVec4) : null);
                    if (array4 != null && array4[num13])
                    {
                        // Same kind as live sync: thin rock keeps its own rooftop next to a structure.
                        terrainGrid.SetTerrain(intVec3, ABBands.RooftopFor(roofDef2, TopRockIfThin(map, intVec3, slot, roofDef2, rocks, noises)));
                    }
                    else if (ABSkySync.IsRooftopRoof(roofDef2))
                    {
                        terrainGrid.SetTerrain(intVec3, ABBands.RooftopFor(roofDef2, TopRockIfThin(map, intVec3, slot, roofDef2, rocks, noises)));
                    }
                    else if (roofDef2 != null)
                    {
                        terrainGrid.SetTerrain(intVec3, ABRockTops.MountainTopOf(TopRock(map, intVec3, slot, rocks, noises)));
                    }
                    else
                    {
                        terrainGrid.SetTerrain(intVec3, ABSkySync.UnroofedTerrain(map, intVec4));
                    }
                }
            }

            // Ore goes into the empty wall cells first: replacing a spawned rock searches every thing list of the map.
            if (walls.Count > 0)
            {
                ABUpperOre.Scatter(map, bands, cellRect, walls);
            }
            for (int w = 0; w < walls.Count; w++)
            {
                if (map.edificeGrid[walls[w]] == null)
                {
                    GenSpawn.Spawn(wallRocks[w], walls[w], map);
                }
                // After the rock: replacing an ore lump under a roof with nothing else to hold it marks a collapse.
                roofGrid.SetRoof(walls[w], RoofDefOf.RoofRockThick);
            }

            // Vanilla reveals the first wall beside open space, including diagonals.
            // Neighbours outside this floor cannot expose its rock.
            foreach (IntVec3 wall in walls)
            {
                if (IsEnclosed(map, cellRect, wall))
                {
                    map.fogGrid.Refog(CellRect.SingleCell(wall));
                }
            }

            CarveTarns(map, cellRect, width, height, array6, edgeDistOut, settings);
        }

        /// <summary>The rock of a top written at generation: the rock in the column below,
        /// else the band's own rock pick for the cell (the rock its walls there would be).</summary>
        private static ThingDef TopRock(Map map, IntVec3 cell, int slot, List<ThingDef> rocks, List<Perlin> noises)
        {
            return ABRockTops.RockBelow(map, new IntVec3(cell.x, 0, cell.z - slot))
                ?? rocks[ABRockGen.PickIndex(noises, cell)];
        }

        private static ThingDef TopRockIfThin(Map map, IntVec3 cell, int slot, RoofDef roofBelow,
            List<ThingDef> rocks, List<Perlin> noises)
        {
            return roofBelow == RoofDefOf.RoofRockThin ? TopRock(map, cell, slot, rocks, noises) : null;
        }

        /// <summary>No tarn water within this many cells of a drop. The user's rule -
        /// "lakes should never spawn on upper levels near the edge" - and a sound one: a
        /// lake lipping over a cliff would need the whole waterfall system (option E) to
        /// make any sense, and looks broken without it.</summary>
        private const int MinTarnEdgeDist = 6;

        /// <summary>Roughly one tarn per this many eligible interior cells.</summary>
        private const int TarnCellsPerSeed = 1100;

        /// <summary>
        /// Tarns: small alpine lakes in the plateau interior, shallow water with a mud
        /// fringe (the moisture field already puts rich soil and mud nearby, so a tarn
        /// reads as the reason that ground is damp).
        ///
        /// SHALLOW ONLY, deliberately: deep water is impassable, and an impassable pocket
        /// on a plateau reachable solely through our wormhole stairs is exactly the kind
        /// of thing that turns into a stuck-pawn report. Shallow water is wadeable, so the
        /// plateau stays fully traversable.
        ///
        /// The edge rule is enforced PER CELL, not on the seed: every water cell must
        /// itself be MinTarnEdgeDist from a drop, so the blob clips itself against the rim
        /// instead of relying on radius arithmetic being right.
        /// </summary>
        private static void CarveTarns(Map map, CellRect rect, int w, int h, byte[] kind,
            int[] edgeDist, ABSettings settings)
        {
            if (settings != null && !settings.naturalPeaks)
            {
                return;
            }
            TerrainDef water = TerrainDefOf.WaterShallow;
            if (water == null)
            {
                return;
            }
            TerrainDef fringe = TerrainDefOf.Mud;
            List<int> seeds = new List<int>();
            for (int i = 0; i < kind.Length; i++)
            {
                if (kind[i] == KindPlateau && edgeDist[i] >= MinTarnEdgeDist + 2)
                {
                    seeds.Add(i);
                }
            }
            if (seeds.Count == 0)
            {
                return;
            }
            int tarns = Mathf.Clamp(seeds.Count / TarnCellsPerSeed, seeds.Count >= 400 ? 1 : 0, 4);
            if (tarns <= 0)
            {
                return;
            }
            TerrainGrid grid = map.terrainGrid;
            int carved = 0;
            for (int t = 0; t < tarns; t++)
            {
                int seed = seeds[Rand.Range(0, seeds.Count)];
                int sx = seed % w;
                int sz = seed / w;
                float radius = Rand.Range(2.2f, 4.2f);
                int reach = Mathf.CeilToInt(radius) + 2;
                for (int dz = -reach; dz <= reach; dz++)
                {
                    for (int dx = -reach; dx <= reach; dx++)
                    {
                        int lx = sx + dx;
                        int lz = sz + dz;
                        if (lx < 0 || lz < 0 || lx >= w || lz >= h)
                        {
                            continue;
                        }
                        int idx = lz * w + lx;
                        if (kind[idx] != KindPlateau || edgeDist[idx] < MinTarnEdgeDist)
                        {
                            continue;
                        }
                        IntVec3 c = new IntVec3(rect.minX + lx, 0, rect.minZ + lz);
                        if (!c.InBounds(map))
                        {
                            continue;
                        }
                        // Deterministic per-cell jitter: an irregular shore instead of a
                        // disc, stable across regeneration.
                        float d = Mathf.Sqrt(dx * dx + dz * dz)
                            + (Rand.ValueSeeded(idx * 977 + 13) - 0.5f) * 0.9f;
                        if (d <= radius)
                        {
                            grid.SetTerrain(c, water);
                            carved++;
                        }
                        else if (fringe != null && d <= radius + 1.1f
                            && grid.TerrainAt(c) != water)
                        {
                            grid.SetTerrain(c, fringe);
                        }
                    }
                }
            }
            if (carved > 0)
            {
                ABLog.Dev("Sky tarns: " + tarns + " attempted, " + carved
                    + " shallow-water cells (all >= " + MinTarnEdgeDist + " cells from any drop).");
            }
        }

        /// <summary>
        /// THE REAL CAUSE OF "TEXTURE OUTLINE ERRORS", fixed at its source.
        ///
        /// Two independent noise fields (meadow and terrace) crossed at cell resolution
        /// speckle the mass into dozens of one- and two-cell wall stubs and pinhole floor
        /// pockets. Every one of those is a real wall/floor boundary, so vanilla draws it
        /// a lip, an outline and an edge shadow - correctly - and the summit ends up laced
        /// with nested rings. Hiding the wall sprites "fixed" the symptom and destroyed
        /// the wall/floor read (minable rock looked like floor, ore veins turned into
        /// glyphs); the honest fix is to stop generating the speckle.
        ///
        /// A majority filter: a wall with 6+ open neighbours dissolves into ledge, a floor
        /// cell with 6+ wall neighbours fills in. Conversions require all EIGHT neighbours
        /// to be inside the mass, which means edgeDist >= 2 - so the rim is never touched
        /// and the "ledge band >= 1 cell" invariant survives untouched. Two passes clears
        /// stubs and pinholes while leaving any 3x3-or-larger formation intact.
        /// </summary>
        private static void Despeckle(byte[] kind, bool[] solid, int w, int h, int passes)
        {
            int count = w * h;
            byte[] next = new byte[count];
            for (int p = 0; p < passes; p++)
            {
                Array.Copy(kind, next, count);
                for (int z = 0; z < h; z++)
                {
                    for (int x = 0; x < w; x++)
                    {
                        int i = z * w + x;
                        if (!solid[i])
                        {
                            continue;
                        }
                        int wall = 0;
                        int open = 0;
                        int inMass = 0;
                        for (int dz = -1; dz <= 1; dz++)
                        {
                            for (int dx = -1; dx <= 1; dx++)
                            {
                                if (dx == 0 && dz == 0)
                                {
                                    continue;
                                }
                                int nx = x + dx;
                                int nz = z + dz;
                                if (nx < 0 || nz < 0 || nx >= w || nz >= h)
                                {
                                    continue;
                                }
                                int n = nz * w + nx;
                                if (!solid[n])
                                {
                                    continue;
                                }
                                inMass++;
                                if (kind[n] == KindWall)
                                {
                                    wall++;
                                }
                                else
                                {
                                    open++;
                                }
                            }
                        }
                        if (inMass < 8)
                        {
                            continue; // rim cell - leave the ledge band alone
                        }
                        if (kind[i] == KindWall)
                        {
                            // 7, not 6, and the difference is visible from orbit.
                            //
                            // At 6 a wall standing on any CONVEX bend of a plateau boundary
                            // has enough open neighbours to dissolve, so two passes chewed
                            // the outermost wall row off every meadow edge and left walkable
                            // ledge floor in its place. Floor against floor gets a fade, not
                            // a lip - which is why the plateau edge stopped reading as a
                            // mountain edge even though the surface's did. At 7 only genuinely
                            // isolated stubs and one-cell spurs dissolve (the speckle this
                            // pass exists for), boundaries survive intact, and the rock walls
                            // sit right at the meadow where VANILLA draws their pale top lip
                            // and dark outline for us.
                            if (open >= 7)
                            {
                                next[i] = KindLedge;
                            }
                        }
                        else if (wall >= 6)
                        {
                            // Filling notches stays at 6: it makes boundaries cleaner rather
                            // than eroding them.
                            next[i] = KindWall;
                        }
                    }
                }
                Array.Copy(next, kind, count);
            }
        }

        /// <summary>Width of the walkable rim before solid rock begins.
        ///
        /// Ported verbatim from V1 - the shape matters enormously. HALF of all cells get
        /// width exactly 1 (n &lt; 0.5), and above that it grows on a 1.6 power curve, so
        /// wide terraces are rare and the mass is mostly ROCK.
        ///
        /// The naive `1 + floor(noise * max)` (uniform 1..5, mean ~3) made almost every
        /// cell a ledge, so no rock ever spawned and the sky read as a flat plate - the
        /// run #8 "ledges don't spawn with rock, it's all flat" report.</summary>
        private static int TerraceWidth(Perlin noise, IntVec3 c, int max)
        {
            float n = Noise01(noise, c);
            if (n < 0.5f || max <= 1)
            {
                return 1;
            }
            int w = 1 + Mathf.FloorToInt(Mathf.Pow(Mathf.InverseLerp(0.5f, 1f, n), 1.6f) * max);
            return Mathf.Clamp(w, 1, max);
        }

        private static bool IsEnclosed(Map map, CellRect floor, IntVec3 wall)
        {
            foreach (IntVec3 offset in GenAdj.AdjacentCells)
            {
                IntVec3 neighbour = wall + offset;
                if (floor.Contains(neighbour) && map.edificeGrid[neighbour]?.def.MakeFog != true)
                {
                    return false;
                }
            }
            return true;
        }

        private static float Noise01(Perlin noise, IntVec3 c)
        {
            return (float)(noise.GetValue(c.x, 0.0, c.z) + 1.0) * 0.5f;
        }

        /// <summary>
        /// §99.o - THE BIOME'S OWN GROUND AT A GIVEN FERTILITY.
        ///
        /// Uses vanilla's OWN selector over the biome's <c>terrainsByFertility</c> table
        /// (rule 36: run vanilla's predicate), which is the same table <c>GenStep_Terrain</c>
        /// reads for the surface - so a plateau is floored with whatever that biome floors
        /// its ground with, at the equivalent fertility.
        ///
        /// ⚠ THIS IS WHAT LETS FOREIGN CONTENT FIND THE UPPER LEVELS AT ALL, and the
        /// Gallatross bones are the case that proved it. Alpha Biomes places them from its
        /// own <c>MapComponentExtender.doMapSpawns</c> at <c>Map.FinalizeInit</c> - AFTER our
        /// carve, so nothing of ours deletes them - walking <c>map.AllCells</c> across every
        /// band. The only thing that decided they never appeared upstairs was
        /// <c>SpecialSpawnsDef.terrainValidationAllowed</c>: the bones require
        /// <c>AB_CrackedMud</c> or <c>AB_RichCrackedMud</c>, and our plateau was hardcoded to
        /// vanilla <c>Soil</c> / <c>SoilRich</c>, which are not on that list. Give the band
        /// the biome's real ground and their own unmodified code places them for us.
        ///
        /// The general lesson is worth more than the one mod: a foreign spawner usually gates
        /// on TERRAIN, so a band floored in generic vanilla terrain is invisible to all of
        /// them at once (rule 54 - search the capability).
        /// </summary>
        private static TerrainDef BiomeGroundAt(BiomeDef biome, float fertility)
        {
            if (biome?.terrainsByFertility == null || biome.terrainsByFertility.Count == 0)
            {
                return null;
            }
            try
            {
                return TerrainThreshold.TerrainAtValue(biome.terrainsByFertility, fertility);
            }
            catch
            {
                return null;
            }
        }

        /// <summary>Arable patches use the band biome's own fertile terrain, so modded
        /// biomes get their native soil instead of a hardcoded vanilla Soil.</summary>
        private static TerrainDef ArableTerrainFor(BiomeDef biome)
        {
            if (biome?.terrainsByFertility != null)
            {
                for (int i = 0; i < biome.terrainsByFertility.Count; i++)
                {
                    TerrainDef t = biome.terrainsByFertility[i].terrain;
                    if (t != null && t.fertility >= 0.7f)
                    {
                        return t;
                    }
                }
            }
            return TerrainDefOf.Soil;
        }
        private static byte[] Classify(bool[] solid, bool[] noMeadow, int w, int h, out int[] edgeDistOut)
        {
            int num = w * h;
            byte[] array = new byte[num];
            int[] array2 = new int[num];
            Queue<int> queue = new Queue<int>();
            for (int i = 0; i < num; i++)
            {
                if (solid[i])
                {
                    array2[i] = int.MaxValue;
                    continue;
                }

                array2[i] = 0;
                queue.Enqueue(i);
            }

            while (queue.Count > 0)
            {
                int num2 = queue.Dequeue();
                int num3 = num2 % w;
                int num4 = num2 / w;
                int num5 = array2[num2] + 1;
                for (int j = -1; j <= 1; j++)
                {
                    for (int k = -1; k <= 1; k++)
                    {
                        if (k == 0 && j == 0)
                        {
                            continue;
                        }

                        int num6 = num3 + k;
                        int num7 = num4 + j;
                        if (num6 >= 0 && num7 >= 0 && num6 < w && num7 < h)
                        {
                            int num8 = num7 * w + num6;
                            if (array2[num8] > num5)
                            {
                                array2[num8] = num5;
                                queue.Enqueue(num8);
                            }
                        }
                    }
                }
            }

            edgeDistOut = array2;
            ABSettings settings = ABMod.Settings;
            if (settings != null && !settings.naturalPeaks)
            {
                for (int l = 0; l < num; l++)
                {
                    if (solid[l])
                    {
                        array[l] = (byte)((array2[l] <= 1) ? 1 : 2);
                    }
                }

                return array;
            }

            float num9 = Mathf.Clamp(settings?.peakMeadowCutoff ?? 0.62f, 0.45f, 0.75f);
            float num10 = Mathf.Clamp(settings?.peakMeadowScale ?? 0.024f, 0.012f, 0.048f);
            int max = Mathf.Clamp(settings?.peakTerraceMax ?? 4, 1, 6);
            Perlin noise = new Perlin(num10, 2.0, 0.5, 5, Rand.Range(0, int.MaxValue), QualityMode.Medium);
            Perlin noise2 = new Perlin(0.035, 2.0, 0.5, 4, Rand.Range(0, int.MaxValue), QualityMode.Medium);
            for (int m = 0; m < num; m++)
            {
                if (solid[m])
                {
                    int newX = m % w;
                    int newZ = m / w;
                    IntVec3 c = new IntVec3(newX, 0, newZ);
                    int num11 = array2[m];
                    if ((noMeadow == null || !noMeadow[m]) && Noise01(noise, c) > num9)
                    {
                        array[m] = (byte)((num11 <= 1) ? 1 : 3);
                    }
                    else
                    {
                        array[m] = (byte)((num11 <= TerraceWidth(noise2, c, max)) ? 1 : 2);
                    }
                }
            }

            Despeckle(array, solid, w, h, 2);
            return array;
        }

        private static bool[] Dilate(bool[] src, int w, int h, int radius)
        {
            bool[] array = new bool[src.Length];
            for (int i = 0; i < h; i++)
            {
                for (int j = 0; j < w; j++)
                {
                    if (!src[i * w + j])
                    {
                        continue;
                    }

                    int num = Math.Max(0, j - radius);
                    int num2 = Math.Min(w - 1, j + radius);
                    int num3 = Math.Max(0, i - radius);
                    int num4 = Math.Min(h - 1, i + radius);
                    for (int k = num3; k <= num4; k++)
                    {
                        for (int l = num; l <= num2; l++)
                        {
                            array[k * w + l] = true;
                        }
                    }
                }
            }

            return array;
        }

        internal static bool PregenRoofOver(Map map, IntVec3 below)
        {
            if (!below.InBounds(map))
            {
                return false;
            }

            if (BuiltBelow(map, below))
            {
                return true;
            }

            RoofGrid roofGrid = map.roofGrid;
            for (int i = 0; i < 8; i++)
            {
                IntVec3 intVec = below + GenAdj.AdjacentCells[i];
                if (intVec.InBounds(map) && roofGrid.RoofAt(intVec) != null && BuiltBelow(map, intVec))
                {
                    return true;
                }
            }

            return false;
        }

        internal static bool BuiltBelow(Map map, IntVec3 below)
        {
            return below.InBounds(map) && BuiltBelow(map, below, map.edificeGrid[below], map.roofGrid.RoofAt(below));
        }

        private static bool BuiltBelow(Map map, IntVec3 below, Building edifice, RoofDef roof)
        {
            if (roof != null && !roof.isNatural)
            {
                return true;
            }

            if (edifice != null && edifice.def != null && !edifice.def.mineable && (edifice.def.building == null || !edifice.def.building.isNaturalRock) && (edifice.def.building == null || edifice.def.building.artificialForMeditationPurposes))
            {
                return true;
            }

            TerrainDef terrainDef = map.terrainGrid.TerrainAt(below);
            return terrainDef != null && !terrainDef.natural && (ABMod.ModContent == null || terrainDef.modContentPack != ABMod.ModContent);
        }

        private const int NoMeadowRadius = 2;

    }
}

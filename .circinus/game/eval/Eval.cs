using System; using System.Linq; using System.Text; using Verse; using RimWorld;
public static class CircinusEval {
  public static string Run() {
    var map = Find.CurrentMap; var sb = new StringBuilder();
    sb.AppendLine("cam "+Find.CameraDriver.MapPosition+" view "+Find.CameraDriver.CurrentViewRect);
    var roofSurf = DefDatabase<TerrainDef>.GetNamed("AB_RoofSurface");
    foreach (var c in new[]{new IntVec3(119,0,351), new IntVec3(119,0,603), new IntVec3(113,0,603), new IntVec3(119,0,346+252)}) sb.AppendLine(c+" "+map.terrainGrid.TerrainAt(c).defName+" edifice "+c.GetEdifice(map));
    return sb.ToString();
  }
}
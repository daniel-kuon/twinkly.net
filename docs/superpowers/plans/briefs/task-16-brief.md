### Task 16: Sphere shapes + coordinate units (Effects)

Spec: "Additions, round 3" → "Shapes placed in the installation", "Units: meters or percent".

**Produces:**
```csharp
public enum CoordinateUnit { Percent, Meters }   // Percent = 0..1 of the installation bounding box (default, = today's normalized coords)
public static class Units {                       // conversions against LedGeometry bbox (min/max per axis, meters)
  public static Vector3 ToNormalized(Vector3 v, CoordinateUnit u, LedGeometry g);
  public static float LengthToNormalized(float length, CoordinateUnit u, LedGeometry g); // meters -> normalized by the largest bbox extent
  public static Vector3 FromNormalized(Vector3 v, CoordinateUnit u, LedGeometry g); }
// Masks: add `CoordinateUnit Unit = CoordinateUnit.Percent` as LAST positional parameter (JSON without it loads as Percent):
//   SliceMask(Axis, Position, Thickness, Unit), BoxMask(Min, Max, Unit), SphereMask(Center, Radius, Unit)
public sealed class SphereEffect : ColorEffect (or PaletteEffect — pick, document) {
  // params (ParamValue, animatable): "x","y","z" (center), "radius", "softness" (0..1 fraction of radius used as falloff)
  public CoordinateUnit Unit { get; set; } = CoordinateUnit.Percent;
  public bool Shell { get; set; }          // true: light only a shell of thickness = softness*radius around the surface
}
```
Distances are computed in METERS space (LedGeometry.Position) so spheres stay round even when the bbox is not a cube; Percent units convert to meters via bbox (per-axis for positions, largest extent for lengths) — document.
Registered in EffectRegistry (family "Shape", display "Sphere") + EffectJson.

**Tests:** `Sphere_LightsOnlyInside` (center of cone, radius 0.3 m → lit LEDs are exactly those within 0.3 m, softness 0); `Sphere_Softness_FallsOff`; `Sphere_Shell_HollowInside`; `Sphere_KeyframedCenter_Moves` (x keyframed 0→1 percent over 2 s: lit centroid moves); `Sphere_PercentVsMeters_Equivalent` (same sphere expressed both ways lights same LEDs); `Masks_UnitDefaultsToPercent_OldJsonLoads`; `Masks_MetersUnit_Works`; JSON round trip.
Commit: `feat(effects): sphere shapes and coordinate units`.

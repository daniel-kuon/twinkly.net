# Designed effects and expression editor (round 8) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Users design their own effects (a layer stack with named number, color and palette parameters, stored in the show, linked to every use), place them like built-in effects with only the defined parameters editable, and write every formula in a box with syntax highlighting and a completion popup.

**Architecture:** Engine first. A `DesignedEffect` (in `Show.Designs`, like groups) owns layers and `DesignParam`s; a `DesignedEffectInstance : Effect` points at it by id and holds per-use values. While an instance renders, the inner layers get an `EffectContext.Design` (`DesignValues`: the scope and the current values); formulas are compiled against that scope, parameters read as slots of `ExprVars.Slots`. Each instance renders a private JSON copy of the design (as group copies do), so state never leaks between uses. The designer is a third mode of the Show screen that reuses the scene editor (`EffectTestViewModel`) on the design's layers. The expression box is a small custom control (TextBox + highlighting presenter + completion popup) fed by an engine-side `ExpressionCatalog`.

**Tech Stack:** .NET 10, Avalonia 12.2.2 (FluentTheme), CommunityToolkit.Mvvm, System.Text.Json, xUnit v3 + Avalonia.Headless.XUnit.

**Spec:** `docs/superpowers/specs/2026-12-20-tree-light-platform-design.md`, section "Additions round 8 (2026-12-22): designed effects, expression editor"; the UI it lands in is "Additions round 7"; groups, presets, expression parameters and packages in the earlier sections.

**Starts after** the round-7 follow-up task (navigation groups, Bake/Backup pages, Settings, tooltips, user guide) has landed. Re-read `ShowView.axaml`, `App.axaml` and `LayerEditorView.axaml` before Tasks 3, 4 and 6: line numbers below may have moved.

## Global Constraints

- Build `src/LightShow.Effects.Tests`, `src/LightShow.App.Tests` and `src/LightShow.App.Desktop` with 0 warnings (`TreatWarningsAsErrors` is on); `dotnet test src/LightShow.Effects.Tests` and `dotnet test src/LightShow.App.Tests` pass after every task. A running app may lock the Desktop bin: stop it before building Desktop.
- No new packages (AvaloniaEdit was checked and is not taken, see Decisions 9).
- Lights: nothing lights before an explicit press (Play, Preview, a click in the effect list); entering the designer lights nothing; leaving it (Done, another mode, another page) stops what it played; ■ switches the lights off. No hardware in tests: `VirtualDevice`, fake sessions and players.
- Every number box: `Converter={x:Static c:NumberText.*}` with `UpdateSourceTrigger=LostFocus` (de-DE: comma and point both work).
- Styles, brushes and control themes only in `src/LightShow.App/App.axaml`. Help is `c:Help` ("?", `**bold**`), no full-width paragraphs; copy in sentence case, units beside values (`TextBlock.unit`).
- Every show edit is a `ShowDocument.Operation` (undo, dirty, autosave); undo also restores `Show.Designs`.
- Old shows and `presets.json` keep loading; `Show.CurrentVersion` stays 1.
- Commit with a pathspec only (`git add <paths>` then `git commit -m ... -- <paths>`), never `git add -A`, never push. Trailer: `Co-Authored-By: Claude Opus 5.5 <noreply@anthropic.com>`.

## Review Focus

- A parameter renamed, removed or retyped while formulas and uses refer to it: rename carries formulas, palette fields and every instance's value along; remove/retype leaves red names and value 0, never an exception or a lost show. Pinned by Task 2 `Renaming_a_parameter_rewrites_formulas_palettes_and_instance_values` and `Removing_or_retyping_a_parameter_never_breaks_rendering`, Task 3 `Renaming_a_parameter_in_the_designer_is_one_undo_step`.
- Two uses of one design playing at once with stateful content (trails, formula speeds integrated by `Phase`): each keeps its own state. Pinned by Task 2 `Instances_keep_their_own_state`.
- A design that ends up inside itself or inside another design (library drag in the designer, a hand-edited file): no recursion, the inner one draws nothing and the renderer says so. Pinned by Task 2 `A_designed_effect_inside_a_design_draws_nothing`, Task 3 `A_design_cannot_hold_group_copies_or_designed_effects`.
- Undo while the designer is open, including an undo that removes the edited design: the designer follows the new objects or closes; no edit lands on a stale object. Pinned by Task 3 `Undo_that_removes_the_design_closes_the_designer`.
- Keys in an expression box with no completion open (Enter, Tab, Esc, arrows, Space on the Show screen) behave as in any text box; with it open they belong to the popup and never reach the Show screen. Pinned by Task 6 `Keys_work_as_usual_while_no_completion_is_open` and `Enter_or_tab_accepts_and_escape_closes`.

## Decisions where the spec leaves a choice

1. **Data model.** `DesignedEffect { Id, Name, Description, List<Layer> Layers, List<DesignParam> Params }` in `Show.Designs` (a plain layer stack like `Scene.Layers`, no time axis: inner layers get the instance's local time). `DesignParam { Name, Label, Description, Type, Default, Min, Max, Unit, Step, Color, Palette }`. `DesignedEffectInstance` saves as `"$type": "designed"`; number values live in the inherited `Effect.Params` (so `ParamValue` fixed/keys/music/formula and the existing `ParamViewModel` are reused), colors in `Colors`, palettes in `Palettes`, all keyed by parameter name; a missing entry uses the parameter's default. Number values are clamped to Min..Max when Min < Max.
2. **Only numbers get the mode switch.** Color and palette values of a use are fixed (picker), because `ParamValue` is a single float. A use that wants a moving color drives a number parameter instead.
3. **Expression scope.** Number `speed` → one slot; color `tint` → slots `tint.r`, `tint.g`, `tint.b`; palette parameters are not formula names, they are picked in palette fields as `param:<name>` (shown "parameter: name"). Built-in names win and are reserved; names are `[A-Za-z][A-Za-z0-9]*`, at most 24, unique and not reserved case-insensitively. Slot reads compile to a bounds-checked helper (missing value = 0), so a stale scope can never throw. Compiled delegates are cached per `ParamScope` object; `DesignedEffect.Scope` returns the same object until a parameter's name or type changes.
4. **Rendering.** Each use renders a private copy of the design, rebuilt when the design's JSON changed (checked once per output frame through `ShowRenderer.Json`, as `GroupInstanceEffect` does). LEDs the design leaves untouched stay transparent. Missing design or a design inside a design: draws nothing (dark over black) plus a renderer warning and a Notice line. Designs may not contain group copies or designed effects (refused when saving as effect and when adding a layer in the designer; the render guard covers hand-edited files). Group copies may contain designed effects.
5. **Designer = a third mode of the Show screen** (`ShowMode.Design`), not a popup: the scene editor already edits a layer stack with the property panel, view and transport. Centre bottom shows the parameter list instead of the lanes; a banner "Designing '…': every use follows." with Done. Play/Preview in the designer loop the whole design through an instance with default values (a single inner layer cannot be rendered without the design's values).
6. **Library.** "My effects" (the open show's designs) are listed first, then "My presets", then built-ins. "New effect", "Edit" (a design is selected) and "Save as effect" (a preset is selected) sit under the list; "Save as effect" also under the scenes. In the designer the library hides "My effects". The library demo of a design renders it against the open show.
7. **Removing a design that is used is refused** (status names the count); undo covers removing an unused one. Renaming a parameter rewrites inner formulas (whole identifiers, also `name.r/g/b`), `param:` palette fields and every use's value key in one undo step. Removing or retyping does not rewrite: formulas show the name red.
8. **Packages need no code**: designs are inside the show file, which packages already carry; a test pins it. A designed effect cannot be saved as a preset (it lives in its show).
9. **Expression editor: custom control, not AvaloniaEdit.** Finding: `Avalonia.AvaloniaEdit` 12.0.0 (nuget.org, MIT, published 2026-04-08, targets net8.0/net10.0, depends on `Avalonia >= 12.0.0`) would resolve against 12.2.2. Not taken: it adds a package (and TextMate grammars for highlighting), its editor text is document-backed (two-way binding to the view models needs glue, no `LostFocus` source trigger), its input stack is weak with Android soft keyboards (the Android head must keep working), and the boxes hold one-line formulas. Avalonia 12.2.2 exposes `protected virtual TextLayout TextPresenter.CreateTextLayout()` and a `TextLayout` constructor taking `IReadOnlyList<ValueSpan<TextRunProperties>>` style overrides, so a `TextPresenter` subclass colors the runs while caret, selection and IME stay the TextBox's own. Completion is a `Popup` with a `ListBox`.
10. **Catalogue lives in the engine** (`LightShow.Effects/Expressions/ExpressionCatalog.cs`) next to the compiler, so a test proves every function and variable of the language is listed. Formula boxes list `t` and the music inputs (the per-LED variables are 0 there); channel boxes list everything. Order: parameters, variables, music, functions, constants, each in catalogue order.

---

### Task 1: Expression scope for defined parameters (engine)

**Files:**
- Create: `src/LightShow.Effects/Show/DesignedEffect.cs` (this task: `DesignParamType`, `DesignParam` only), `src/LightShow.Effects/Expressions/ParamScope.cs`
- Modify: `src/LightShow.Effects/Expressions/ExpressionCompiler.cs`, `src/LightShow.Effects/Expressions/ExpressionEffect.cs`, `src/LightShow.Effects/Params.cs` (`ExpressionParam`), `src/LightShow.Effects/EffectContext.cs`, `src/LightShow.Effects/Catalog/Fx.cs` (`CatalogEffect.Phase`)
- Test: `src/LightShow.Effects.Tests/DesignScopeTests.cs` (new)

**Interfaces:**
- Produces (`Show/DesignedEffect.cs`):
  ```csharp
  public enum DesignParamType { Number, Color, Palette }
  public sealed class DesignParam
  {
      public string Name { get; set; } = "";        // the formula name
      public string Label { get; set; } = "";
      public string Description { get; set; } = "";
      public DesignParamType Type { get; set; }
      public float Default { get; set; }            // Number
      public float Min { get; set; }                // Number, 0
      public float Max { get; set; } = 1f;          // Number
      public string Unit { get; set; } = "";        // Number
      public float Step { get; set; } = 0.01f;      // Number: slider step
      public Rgb Color { get; set; } = Rgb.White;   // Color: default
      public string Palette { get; set; } = "Rainbow"; // Palette: default palette name
      [JsonIgnore] public string Shown => Label.Length > 0 ? Label : Name;
  }
  ```
- Produces (`Expressions/ParamScope.cs`):
  ```csharp
  public sealed class ParamScope
  {
      public const int MaxNameLength = 24;
      public ParamScope(IEnumerable<DesignParam> parameters); // snapshot of names and types
      public IReadOnlyList<string> Slots { get; }        // number "speed"; color "tint.r","tint.g","tint.b", in parameter order
      public IReadOnlyList<string> PaletteNames { get; }
      public int SlotOf(string name);                     // ordinal; -1 if none
      /// null if fine, else the message to show.
      public static string? CheckName(string name, IEnumerable<string> taken);
  }
  public sealed record DesignValues(ParamScope Scope, float[] Slots, IReadOnlyDictionary<string, string> Palettes);
  ```
  `CheckName` messages, exact: `""`/blank → `"Give the parameter a name."`; not `^[A-Za-z][A-Za-z0-9]*$` or longer than 24 → `"Use letters and digits only, starting with a letter (at most 24)."`; in `ExpressionCompiler.ReservedNames` (case ignored) → `$"'{name}' is a built-in name of formulas; pick another."`; in `taken` (case ignored) → `$"Another parameter is already called '{name}'."`.
- Produces: `EffectContext.Design { get; init; }` (`DesignValues?`, null outside a designed effect); `ExprVars.Slots { get; set; }` (`float[]?`, a property, so the compiler's `GetField` lookup never sees it).
- Produces (`ExpressionCompiler`):
  - `public sealed class ExpressionException(string message, int position) : FormatException(message) { public int Position { get; } }` — `Parser.Error` throws it; messages unchanged ("… at position N.").
  - `public static IReadOnlySet<string> ReservedNames` — the public float fields of `ExprVars`, `pi`, every method of `Functions`.
  - `Compile(string expression, ParamScope? scope = null)`; `TryCompile(string? expression, ParamScope? scope, out Func<ExprVars, float>? fn, out string? error)` (the existing 3-argument overload = scope null); `public static ExpressionException? Check(string? expression, ParamScope? scope)` — parses (same parser, no `Lambda.Compile`), returns the error or null; null/over-long input gives an exception at position 0.
  - Name lookup in `Primary`: `pi` → `ExprVars` float field → scope slot. After an identifier, `.` followed by a letter reads a member (`tint.g`) and the whole dotted name is looked up in the scope. Unknown → `"Unknown variable '<name>'"` at the name's start. A slot compiles to `Expression.Call(SlotMethod, Expression.Property(v, "Slots"), Expression.Constant(index))` with `private static float Slot(float[]? s, int k) => s != null && (uint)k < (uint)s.Length ? s[k] : 0f;` (outside `Functions`, so not callable by name).
- Produces: `ExpressionEffect.UseScope(ParamScope? scope)` — recompiles the channels and the base when `scope` is another object than the last one (`Errors`/`BaseError` then describe that scope); `Render` first calls `UseScope(c.Design?.Scope)` and sets `v.Slots = c.Design?.Slots`.
- Produces: `ExpressionParam.ErrorIn(ParamScope? scope)`; `Error => ErrorIn(null)`; `Eval` compiles against `c.Design?.Scope` (one cached `Program(Fn, Error, Scope)` reference, replaced when the scope object differs) and passes `Slots = c.Design?.Slots`.
- `CatalogEffect.Phase`: the `past` context also gets `Design = c.Design` (a formula speed inside a design reads the design's current values for the past steps).

- [ ] **Step 1: Write the failing tests** (`DesignScopeTests`; `scope = new ParamScope([new() { Name = "speed" }, new() { Name = "tint", Type = DesignParamType.Color }, new() { Name = "glow", Type = DesignParamType.Palette }])`, values `[0.5f, 0f, 0.25f, 0f]`)

```csharp
[Fact] public void Number_and_color_parameters_compile_to_slots()
{
    Assert.Equal(["speed", "tint.r", "tint.g", "tint.b"], scope.Slots);
    Assert.Equal(["glow"], scope.PaletteNames);
    Assert.Equal(1.25f, ExpressionCompiler.Compile("speed * 2 + tint.g", scope)(new ExprVars { Slots = [0.5f, 0f, 0.25f, 0f] }), 6);
}

[Fact] public void Unknown_names_are_errors_with_their_position()
{
    Assert.Equal("Unknown variable 'speed' at position 0.", ExpressionCompiler.Check("speed", null)!.Message);
    Assert.Equal("Unknown variable 'tint.x' at position 4.", ExpressionCompiler.Check("1 + tint.x", scope)!.Message);
    Assert.Equal("Unknown variable 'glow' at position 0.", ExpressionCompiler.Check("glow", scope)!.Message); // palettes are no formula names
    Assert.Equal(4, ExpressionCompiler.Check("1 + * 2", null)!.Position);
    Assert.Null(ExpressionCompiler.Check("sin(t) * speed", scope));
}

[Fact] public void Missing_slot_values_read_as_zero()
{
    Assert.Equal(1f, ExpressionCompiler.Compile("speed + 1", scope)(default));
    Assert.Equal(0f, ExpressionCompiler.Compile("tint.b", scope)(new ExprVars { Slots = [1f] }));
}

[Theory]
[InlineData("speed", null)]
[InlineData("", "Give the parameter a name.")]
[InlineData("2fast", "Use letters and digits only, starting with a letter (at most 24).")]
[InlineData("my speed", "Use letters and digits only, starting with a letter (at most 24).")]
[InlineData("aaaaaaaaaaaaaaaaaaaaaaaaa", "Use letters and digits only, starting with a letter (at most 24).")]
[InlineData("sin", "'sin' is a built-in name of formulas; pick another.")]
[InlineData("PI", "'PI' is a built-in name of formulas; pick another.")]
[InlineData("beat", "'beat' is a built-in name of formulas; pick another.")]
public void Parameter_names_are_checked(string name, string? error) => Assert.Equal(error, ParamScope.CheckName(name, ["glow"]));
// plus: Assert.Equal("Another parameter is already called 'Glow'.", ParamScope.CheckName("Glow", ["glow"]));
```

Further tests, same file:
- `Expression_effect_reads_parameters_from_the_context`: `new ExpressionEffect { Mode = Rgb, Channel1 = "speed", Channel2 = "tint.g", Channel3 = "0" }` → `Errors[0] == "Unknown variable 'speed' at position 0."`; render on `Kit.Line()` with `Design = new DesignValues(scope, [0.5f, 0, 0.25f, 0], new Dictionary<string, string>())` → `output[0]` is (0.5, 0.25, 0, 1) and `Errors[0]` is null; `UseScope(null)` → the error is back.
- `Formula_params_read_parameters_from_the_context`: `new ExpressionParam("speed * 4")`: `Eval(ctx, 0) == 2f`, `ErrorIn(scope)` null, `Error == "Unknown variable 'speed' at position 0."`, `Eval` without `Design` is 0.
- `A_formula_speed_inside_a_design_integrates_the_design_values`: `RainbowAngle` with `Params["speed"] = new ExpressionParam("speed")` rendered at local time 1.5 under `Design` slots `[2f, …]` equals (per channel, 1e-4) a `RainbowAngle` with `ConstantParam(2)` at 1.5.
- Existing `ExpressionTests` stay green (messages unchanged).

- [ ] **Step 2: Run to see them fail.** Run: `dotnet test src/LightShow.Effects.Tests --filter FullyQualifiedName~DesignScopeTests`. Expected: compile errors (`ParamScope`, `DesignParam`, `Check`, `Slots`).
- [ ] **Step 3: Implement** the interfaces above.
- [ ] **Step 4: Run all engine tests.** Run: `dotnet test src/LightShow.Effects.Tests`. Expected: all pass.
- [ ] **Step 5: Commit** `feat(effects): formulas read defined parameters through a compile-time scope`.

### Task 2: Designed effects in the engine: model, rendering, JSON, rename

**Files:**
- Modify: `src/LightShow.Effects/Show/DesignedEffect.cs` (add `DesignedEffect`), `src/LightShow.Effects/Show/Show.cs`, `src/LightShow.Effects/Show/ShowRenderer.cs` (`Json`, `Simulates`), `src/LightShow.Effects/EffectRegistry.cs`, `src/LightShow.Effects/Catalog/Fx.cs` (`PaletteEffect`)
- Create: `src/LightShow.Effects/Show/DesignedEffectInstance.cs`
- Test: `src/LightShow.Effects.Tests/DesignedEffectTests.cs` (new; uses `Kit` from `ShowTests.cs`)

**Interfaces:**
- Consumes: Task 1 (`DesignParam`, `ParamScope`, `DesignValues`, `EffectContext.Design`, `ExpressionEffect.UseScope`).
- Produces:
  ```csharp
  public sealed class DesignedEffect
  {
      public const string Family = "My effects";
      public string Id { get; set; } = Guid.NewGuid().ToString("N");
      public string Name { get; set; } = "";
      public string Description { get; set; } = "";
      public List<Layer> Layers { get; set; } = [];
      public List<DesignParam> Params { get; set; } = [];
      [JsonIgnore] public ParamScope Scope { get; }   // same object while every parameter's Name and Type stay the same
      /// ("design:" + Id, Name, Family, Description, or "Your own effect." when blank, () => new DesignedEffectInstance { DefinitionId = Id })
      public EffectInfo ToInfo();
      public static string? IdOf(EffectInfo info);    // the Id of a ToInfo() entry, else null
      /// Deep copies through JSON. ArgumentException "A designed effect cannot contain group copies or other designed effects; take them out first."
      public static DesignedEffect FromLayers(string name, IEnumerable<Layer> layers);
  }
  public sealed class DesignedEffectInstance : Effect   // registered as "designed" beside "group", not in EffectRegistry.All
  {
      public string DefinitionId { get; set; } = "";
      [JsonObjectCreationHandling(Populate)] public Dictionary<string, Rgb> Colors { get; } = new();
      [JsonObjectCreationHandling(Populate)] public Dictionary<string, string> Palettes { get; } = new();
      // numbers: Effect.Params, by DesignParam.Name
  }
  ```
  On `Show`: `public List<DesignedEffect> Designs { get; set; } = [];`, `public IEnumerable<Effect> AllEffects()` (scenes' layers, timelines' and groups' clips, designs' layers), `public string UniqueDesignName(string wanted)` (wanted, else "wanted (2)", "(3)", …, case ignored), `public void RenameDesignParam(DesignedEffect design, string from, string to)` (ArgumentException with the `CheckName` message when `to` is not allowed; nothing changes then).
  `PaletteEffect.ParamPrefix = "param:"`; `PalFor(c)`: a name `param:<p>` uses `c.Design?.Palettes[p]` when present, then the usual lookup (unknown → first built-in, as today).
  `ShowRenderer.Json(object definition)` (was `GroupDefinition`; same per-frame cache). Renderer warning texts, exact: `MissingDesign = "A clip or layer uses a designed effect that is not in this show; it draws nothing."`, `NestedDesign = "A designed effect inside another designed effect draws nothing."` (public consts on `DesignedEffectInstance`).
- `DesignedEffectInstance.Render(c, localTime, below, output)`:
  1. `c.Renderer` null → return. `c.Design != null` → `Warn(NestedDesign)`, return. Design not in `owner.Show.Designs` → `Warn(MissingDesign)`, return.
  2. Private copy: `json = owner.Json(design)`; if it differs from the last one (or another renderer), deserialize `List<Layer>` from the design's layers (`ShowStore.Options`) and keep it; `Reset()` resets the copy's effects.
  3. Values: `float[] slots` shaped like `design.Scope.Slots`: number → `Params[name].Eval(c, localTime)` or `Default`, clamped to Min..Max when Min < Max; color → `Colors[name]` or `Color`, three slots; palettes → `Palettes[name]` or `Palette`.
  4. `Compositor.ComposeRgba(copy.Select(l => (l, localTime)), new EffectContext { Time, Dt, Geometry, Music, MusicAt, Seed, Renderer = c.Renderer, Design = new DesignValues(design.Scope, slots, palettes) }, output)`.
- `ShowRenderer.Simulates` also looks into the layers of designs that instances point at (each design once), so a design with a modifier renders in fixed steps.
- Rename: identifiers matched by `(?<![A-Za-z0-9.])` + escaped `from` + `(?![A-Za-z0-9])` in every `ExpressionEffect` Base/Channel1-3 and every `ExpressionParam` of the design's layers (params replaced by new records); `PaletteName == "param:" + from` → `"param:" + to`; in every instance of the design (`AllEffects()`), the keys of `Params`, `Colors`, `Palettes` move; then the parameter's `Name`.

- [ ] **Step 1: Write the failing tests** (`DesignedEffectTests`; helper `Design(params DesignParam[])` with one `ExpressionEffect { Mode = Rgb, Channel1 = "speed", Channel2 = "tint.g", Channel3 = "0" }` layer, params `speed` (default 0.25, Min 0, Max 1) and `tint` (Color (0, 0.5, 0)); helper `Render(show, effect(s), t)` places each effect as a 100 s clip on its own track and returns `renderer.At(timeline, t, Kit.Line())`)

```csharp
[Fact] public void An_instance_draws_the_design_with_its_own_values()
{
    var plain = new DesignedEffectInstance { DefinitionId = design.Id };
    Assert.Equal(new Rgb(0.25f, 0.5f, 0), Render(show, plain, 0)[0]);
    var own = new DesignedEffectInstance { DefinitionId = design.Id };
    own.Params["speed"] = new ConstantParam(0.75f);
    own.Colors["tint"] = new Rgb(0, 1, 0);
    Assert.Equal(new Rgb(0.75f, 1, 0), Render(show, own, 0)[0]);
}

[Fact] public void A_missing_design_draws_nothing_and_says_so()
{
    // a red Solid on track 0, an instance of "gone" on track 1
    Assert.All(frame, px => Assert.Equal(Kit.Red, px));
    Assert.Contains(DesignedEffectInstance.MissingDesign, renderer.Warnings);
}
```

Further tests, same file:
- `Keyframed_and_formula_values_follow_the_clip_time`: `KeyframeParam([new(0, 0), new(2, 1)])` → R 0.5 at t=1; `new ExpressionParam("t / 4")` → R 0.5 at t=2.
- `Numbers_are_kept_between_min_and_max`: `ConstantParam(3)` → R 1; `ConstantParam(-1)` → R 0.
- `A_palette_parameter_picks_the_palette`: design `[HeightGradient { PaletteName = "param:glow" }]`, `glow` default "Ice"; instance `Palettes["glow"] = "Fire"` renders like a plain `HeightGradient { PaletteName = "Fire" }` (`Kit.AssertClose`, 1e-5); without a value like `"Ice"`.
- `Editing_the_design_changes_every_instance`: two instances on two tracks render R 0.25; `Channel1 = "1 - speed"` → the next frame is R 0.75 for both.
- `Instances_keep_their_own_state`: design `[RainbowAngle { Params["speed"] = ExpressionParam("speed") }]`; track A (mask `ChainRangeMask("a", 0, 15)`) instance speed 0.5, track B (mask 16..30) speed 2; `Play` to 3 s at 30 fps; LEDs 0..15 equal those of a timeline with track A alone (1e-4).
- `A_design_with_a_modifier_renders_the_same_at_any_frame_rate`: design `[Sparkle, Trail]`, `Play` to 2 s at 15 and at 60 fps → equal (1e-4).
- `A_designed_effect_inside_a_design_draws_nothing`: design A's layers `[Solid red, instance of A]` → every LED red, `NestedDesign` in `Warnings`, no stack overflow.
- `Designs_and_instances_survive_saving`: `ShowStore.Save` then `Load` → design Id, Name, Description, every `DesignParam` property, layer types; instance `DefinitionId`, `Params`, `Colors`, `Palettes` equal. `Old_shows_load_without_designs`: `{"Version":1,"Scenes":[],"Timelines":[]}` loads with `Designs` empty.
- `From_layers_copies_and_refuses_group_copies_and_designs`: copies are not the same objects and render alike; a `GroupInstanceEffect` or `DesignedEffectInstance` layer throws with the exact message.
- `Renaming_a_parameter_rewrites_formulas_palettes_and_instance_values`: layers `ExpressionEffect { Base = "speed", Channel1 = "speed + speedy", Channel2 = "tint.r" }` and `HeightGradient { PaletteName = "param:glow", Params["speed"] = ExpressionParam("speed * 2") }`; rename speed→pace, tint→shade, glow→ember → `Base == "pace"`, `Channel1 == "pace + speedy"`, `Channel2 == "shade.r"`, `HeightGradient.Params["speed"] == new ExpressionParam("pace * 2")` (its own key unchanged), `PaletteName == "param:ember"`, an instance's `Params`/`Colors`/`Palettes` hold the old values under the new keys only. `RenameDesignParam(design, "pace", "sin")` throws `ArgumentException` and changes nothing.
- `Removing_or_retyping_a_parameter_never_breaks_rendering`: `design.Params.Clear()` → R 0, no exception; `speed` retyped to `Color` → R 0.
- `Unique_design_names`: with "Glow" present, `UniqueDesignName("glow") == "glow (2)"`, then `"glow (3)"`.

- [ ] **Step 2: Run to see them fail.** Run: `dotnet test src/LightShow.Effects.Tests --filter FullyQualifiedName~DesignedEffectTests`. Expected: compile errors.
- [ ] **Step 3: Implement** the interfaces above.
- [ ] **Step 4: Run all engine tests.** Run: `dotnet test src/LightShow.Effects.Tests`. Expected: all pass (group and bake tests included).
- [ ] **Step 5: Commit** `feat(effects): designed effects with defined parameters, linked uses and private render copies`.

### Task 3: Effect designer on the Show screen, save as effect, library

**Files:**
- Modify: `src/LightShow.App/ShowDocument.cs` (`Step` also replaces `Designs`)
- Modify: `src/LightShow.App/Pages/EffectEditorParts.cs` (`EditorContext.Design`), `src/LightShow.App/Pages/EffectTestViewModel.cs`, `src/LightShow.App/Pages/ShowViewModel.cs`, `src/LightShow.App/Pages/ShowView.axaml`, `src/LightShow.App/Pages/EffectLibraryViewModel.cs`, `src/LightShow.App/Pages/EffectLibraryView.axaml` (demo binds `Show`), `src/LightShow.App/Pages/TimelineViewModel.cs` (library designs, reload), `src/LightShow.App/Controls/EffectDemoView.cs`
- Create: `src/LightShow.App/Pages/DesignerViewModel.cs`, `src/LightShow.App/Pages/DesignerView.axaml`, `src/LightShow.App/Pages/DesignerView.axaml.cs`
- Test: `src/LightShow.App.Tests/DesignerTests.cs` (new; fixture = the `ShowTests` constructor), `src/LightShow.App.Tests/ShowDocumentTests.cs`

**Interfaces:**
- Consumes: Task 2 (`DesignedEffect`, `FromLayers`, `UniqueDesignName`, `RenameDesignParam`, `AllEffects`, `ToInfo`, `IdOf`).
- Produces, `EditorContext.Design { get; set; }` (`DesignedEffect?`): the design whose layers are edited.
- Produces, `EffectTestViewModel`:
  - `[ObservableProperty] public partial DesignedEffect? EditedDesign { get; private set; }`, `public DesignerViewModel? Designer` (raised with it).
  - `public async Task EditDesign(DesignedEffect? design)`: stops what plays, sets `EditedDesign`, `_ctx.Design`, `Designer`, rebuilds the layer list, `Library.Reload()`.
  - `public DesignedEffect CreateDesign(string name, IEnumerable<Layer> layers)`: `FromLayers(show.UniqueDesignName(name), layers)` added in one `Operation`; lets the `ArgumentException` through.
  - `public static Scene DesignScene(DesignedEffect d)` = one layer with `new DesignedEffectInstance { DefinitionId = d.Id }`.
  - Layer list, `AddLayer`, `RemoveLayer`, `MoveLayer` work on `EditedDesign?.Layers ?? SelectedScene.Scene.Layers`. With a design: `Play` and `Preview` loop `DesignScene(EditedDesign)`; `AddLayer` of a group copy or designed effect is refused with `Status = "A designed effect cannot contain group copies or other designed effects."`.
  - `[RelayCommand] RemoveDesign()`: used (`AllEffects()` instances of it > 0) → `Status = $"'{name}' is used by {n} clip(s) or layer(s); remove those first."`; else removed in one step, then `EditDesign(null)`.
  - Undo, redo, `SyncShow`: `EditedDesign` is found again by `Id` in the new objects; gone → `EditDesign(null)`.
- Produces, `DesignerViewModel(DesignedEffect design, Show show, Action<object?, Action> operation, Action<bool> changed, IReadOnlyList<PaletteChoice> palettes)` (`changed(true)` = names or types changed: the part rebuilds its layer editors; `changed(false)`: the library reloads):
  - `string Name`, `string Description`; `ObservableCollection<DesignParamViewModel> Params`; `[RelayCommand] AddParam(DesignParamType type)` → first free of "value"/"color"/"palette", then "value2", … (case ignored); a number starts Default 0.5, Min 0, Max 1, Step 0.01; `[RelayCommand] RemoveParam(DesignParamViewModel p)`.
- Produces, `DesignParamViewModel`: `string Name` (invalid → `string? NameError` = `ParamScope.CheckName(...)`, the model keeps its name; valid and different → `show.RenameDesignParam` inside one operation), `Label`, `Description`, `DesignParamType Type` (+ `IsNumber`, `IsColor`, `IsPalette`), `double Default, Min, Max, Step`, `string Unit` (Min ≥ Max → `RangeError = "Min must be below max."`, not stored; Default is clamped into Min..Max), `string ColorHex` (`ColorText`), `PaletteChoice? DefaultPalette`.
- Produces, `ShowViewModel`: `ShowMode.Design`, `IsDesignMode`; the Effects part is active in Scene and Design mode (`Library`, `Positions`, `Colors`, `Handles`, transport, undo routing). `SwitchTo` between Scene and Design only stops the Effects part (no leave/enter). Commands: `EditDesign(DesignedEffect)`, `CloseDesign()` (→ Timeline), `NewDesign()` (`CreateDesign("Effect", [])`), `SaveSceneAsEffect()` (scene mode, layers of the edited scene, name = scene name), `SavePresetAsEffect()` (`Library.Selected` is a preset: one layer of `Info.Create()`, name = preset name), `EditSelectedDesign()` (`Library.Selected.IsDesign`). Each new design is opened in the designer; a refused one leaves its message in `Status`. `EditedDesign` turning null while in Design mode switches to Timeline.
- Produces, `EffectLibraryViewModel`: ctor gains `Func<IEnumerable<DesignedEffect>>? designs = null` and `Func<Show>? show = null` (what design demos render against); order designs ("My effects"), presets, built-ins; `public void Reload()` (selection kept by `TypeName`); `EffectLibraryItem.IsDesign`, `DesignId`, `Show? Show`. The Effects part passes `() => EditedDesign == null ? show.Designs : []`, the Timeline part `() => show.Designs`; both call `Library.Reload()` in `SyncShow`/`Entered`.
- Produces, `EffectDemoView.ShowProperty` (`StyledProperty<Show?>`): the demo renders against it (a new `Show` when null).
- View: `ShowView.axaml` design mode: banner `Border.banner` "Designing '{Name}': every use follows." with Done (`CloseDesignCommand`) and Remove; centre bottom `p:DesignerView` (DataContext `Effects.Designer`) in place of the lanes and the timeline bar (transport stays); right panel shows layers + `LayerEditorView` in Design mode as in Scene mode; under the library: New effect, Edit (visible `Library.Selected.IsDesign`), Save as effect (visible `Library.Selected.IsPreset`); scenes section: Save as effect. `DesignerView`: name, description, one row per parameter (name box `LostFocus`, type, remove icon) with its fields below; `c:Help` on the name: "Used in formulas: **speed**, or for a color **tint.r**, **tint.g**, **tint.b**. Letters and digits, starting with a letter."; on Step: "How far the slider moves per step on the uses."; add buttons "+ Number", "+ Color", "+ Palette".

- [ ] **Step 1: Write the failing tests** (`DesignerTests`)

```csharp
[AvaloniaFact] public async Task Saving_a_scene_as_effect_makes_a_design_and_opens_it_in_the_designer()
{
    _show.Entered();
    _show.EditedScene = _show.Effects.Scenes[0];           // two layers added through AddLayer
    await _show.SaveSceneAsEffectCommand.ExecuteAsync(null);
    var design = Assert.Single(_doc.Show.Designs);
    Assert.Equal("Scene 1", design.Name);
    Assert.Equal(2, design.Layers.Count);
    Assert.NotSame(_doc.Show.Scenes[0].Layers[0], design.Layers[0]);
    Assert.Equal(ShowMode.Design, _show.Mode);
    Assert.Equal(2, _show.Effects.Layers.Count);
    Assert.DoesNotContain(_show.Library.Items, i => i.IsDesign); // the designer hides My effects
    await _show.CloseDesignCommand.ExecuteAsync(null);
    Assert.Contains(_show.Library.Items, i => i.IsDesign && i.Name == "Scene 1"); // the timeline's list has it
}

[AvaloniaFact] public async Task The_designer_lights_nothing_until_play_and_done_switches_off()
{
    await _show.NewDesignCommand.ExecuteAsync(null);
    Assert.False(_engine.IsRunning);
    await _show.PlayPauseCommand.ExecuteAsync(null);
    Assert.True(_engine.IsRunning);
    await _show.CloseDesignCommand.ExecuteAsync(null);
    Assert.False(_engine.IsRunning);
    Assert.True(_device.IsOff);
    Assert.Equal(ShowMode.Timeline, _show.Mode);
}
```

Further tests, same file:
- `Saving_a_preset_as_effect_makes_a_one_layer_design`: `_ws.Presets.Save("Warm sweep", new PlaneSweep())`, select it in `_show.Library`, `SavePresetAsEffectCommand` → one design "Warm sweep" with one `PlaneSweep` layer, Design mode.
- `Playing_a_design_uses_its_parameter_defaults`: design with `glow` (default 0.5) and an `ExpressionEffect` Rgb `"glow"`, `"0"`, `"0"`; `OnLights = false`, play → `Until(() => _show.Colors?[0].R is > 0.49f and < 0.51f)`.
- `Parameter_names_are_checked_before_they_are_stored`: `Designer.AddParamCommand.Execute(Number)` → name "value"; set `Name = "sin"` → `NameError == "'sin' is a built-in name of formulas; pick another."` and the model's name is still "value"; a second param "value2" renamed to "Value" → "Another parameter is already called 'Value'."
- `Renaming_a_parameter_in_the_designer_is_one_undo_step`: channel `"glow * 2"`, rename to "shine" → channel `"shine * 2"`; `_show.UndoCommand` → `"glow * 2"` and the designer lists "glow".
- `Undo_that_removes_the_design_closes_the_designer`: `NewDesign`, then `Undo` → `Designs` empty, `Mode == Timeline`, `Effects.EditedDesign` null.
- `A_design_cannot_hold_group_copies_or_designed_effects`: in the designer, `Effects.SelectedEffect = other.ToInfo()`, `AddLayer` → layers unchanged, status is the refusal text.
- `Removing_a_used_design_is_refused`: one timeline clip uses it → `RemoveDesign` keeps it, status `"'Effect' is used by 1 clip(s) or layer(s); remove those first."`.
- `Number_fields_of_a_parameter_take_comma_and_point` (view, `de-DE`): in `DesignerView`, Default box "0,5" + focus away → `Default == 0.5f`; Max box "0.75" → `Max == 0.75f`.
- In `ShowDocumentTests`: `Undo_brings_back_the_designed_effects`: `Operation(null, () => doc.Show.Designs.Add(new() { Name = "A" }))`, `Undo` → empty, `Redo` → one named "A".
- `Screenshot_of_the_effect_designer` (`LIGHTSHOW_RENDER=1`, pattern of `ShowTests.Screenshot_of_the_show_screen`, 1400×860 `MainView`): a 300-LED tree, a design "Glowing spiral" with params `speed` (number, unit "turns/s"), `tint` (color), `glow` (palette), layers Spiral + Trail, selected layer Spiral; writes `.superpowers/sdd/2026-12-22-designed-effects/designer.png`.

- [ ] **Step 2: Run to see them fail.** Run: `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~DesignerTests|FullyQualifiedName~ShowDocumentTests"`. Expected: compile errors.
- [ ] **Step 3: Implement** the interfaces and view above.
- [ ] **Step 4: Run all app tests.** Run: `dotnet test src/LightShow.App.Tests`. Expected: all pass (existing `ShowTests` mode tests unchanged).
- [ ] **Step 5: Commit** `feat(app): effect designer on the Show screen, save scenes and presets as effects, My effects in the library`.

### Task 4: Using designed effects: property panel, palette parameters, notices, presets, packages

**Files:**
- Modify: `src/LightShow.App/Pages/EffectEditorParts.cs` (`LayerViewModel` design branch; `ColorValueViewModel` extracted from `BallViewModel`; `PaletteParamViewModel`; `PaletteChoice.Display`; `ParamViewModel.Help`/`Step` init; `EditorContext.EditDesign`)
- Modify: `src/LightShow.App/Pages/LayerEditorView.axaml`, `src/LightShow.App/Pages/ParamEditorView.axaml` (slider `SmallChange="{Binding Step}"`)
- Modify: `src/LightShow.App/Pages/TimelineViewModel.cs` (`TitleOf`, `Validate`, `DesignRequested`), `src/LightShow.App/Pages/EffectTestViewModel.cs` (`Validate`, `DesignRequested`), `src/LightShow.App/Pages/ShowViewModel.cs` (subscribes), `src/LightShow.App/PresetLibrary.cs`
- Test: `src/LightShow.App.Tests/DesignerTests.cs`, `src/LightShow.App.Tests/PresetTests.cs`, `src/LightShow.App.Tests/BakeTests.cs` (package tests live there)

**Interfaces:**
- Consumes: Task 2 instance model; Task 3 `EditorContext.Design`, `ShowViewModel.EditDesignCommand`.
- Produces, `LayerViewModel` when `Layer.Content is DesignedEffectInstance inst`: `bool IsDesign`; `Title` = design name, or "Missing effect"; `Params` = one `ParamViewModel` per number parameter (store → `inst.Params[name]`, value `inst.Params[name]` or `ConstantParam(Default)`, `range: (Min, Max)`, `unit: Unit`, `label: Shown`, `Help = Description` (blank → null), `Step = Step`); `ObservableCollection<ColorValueViewModel> DesignColors` (one per color parameter, store → `inst.Colors[name]`); `ObservableCollection<PaletteParamViewModel> DesignPalettes` (store → `inst.Palettes[name]`); no color, effect, position or expression section; Layer/Masks sections stay; `[RelayCommand] EditDesign()` → `_ctx.EditDesign?.Invoke(inst.DefinitionId)`.
- Produces: `ColorValueViewModel(string label, string? help, Rgb color, Action<Rgb> store)` with `Red`, `Green`, `Blue`, `ColorHex` (the color logic of `BallViewModel`, which now derives from it); `PaletteParamViewModel(string label, string? help, IReadOnlyList<PaletteChoice> choices, string name, Action<string> store)` with `SelectedPalette`.
- Produces: `PaletteChoice.Display { get; init; }`, `ToString() => Display ?? Name`. Inside a design (`_ctx.Design != null`) a palette effect's `Palettes` add, per palette parameter, `new PaletteChoice("param:" + name, stops of its default palette) { Display = "parameter: " + name }`.
- Produces: `ParamViewModel.Help { get; init; }` (defaults to `ParamHelp.For(Label)`), `ParamViewModel.Step { get; init; }` (default 0.01).
- Produces: `EditorContext.EditDesign { get; set; }` (`Action<string>?`); both parts set it to raise `public event Action<string>? DesignRequested`; `ShowViewModel` subscribes and runs `EditDesignCommand` with the design of that id.
- `TitleOf`: `DesignedEffectInstance` → design name, or "(missing effect)". Both parts' `Validate` add `DesignedEffectInstance.MissingDesign` once when any instance's design is gone.
- `PresetLibrary.Save` throws `ArgumentException("A designed effect lives in its show, so it cannot be a preset.")` for a `DesignedEffectInstance`.
- View: `LayerEditorView` section `Expander` key "Parameters" (visible `IsDesign`): the number `ParamEditorView`s, a row per color (label, hex box `LostFocus`, swatch, `c:Help`), a row per palette (label, combo, `c:Help`), button "Edit design…".

- [ ] **Step 1: Write the failing tests** (`DesignerTests`; design "Glow" with `speed` (Number, Label "Speed", Description "How fast", Min 0, Max 4, Unit "×"), `tint` (Color), `glow` (Palette))

```csharp
[Fact] public void A_use_shows_only_the_defined_parameters()
{
    var layer = new LayerViewModel(new Layer { Content = new DesignedEffectInstance { DefinitionId = design.Id } }, ctx);
    Assert.True(layer.IsDesign);
    Assert.Equal("Glow", layer.Title);
    var speed = Assert.Single(layer.Params);
    Assert.Equal(("Speed", 0.0, 4.0, "×", "How fast"), (speed.Label, speed.Min, speed.Max, speed.Unit, speed.Help));
    Assert.Single(layer.DesignColors);
    Assert.Single(layer.DesignPalettes);
    Assert.False(layer.HasEffectSection || layer.HasColorSection || layer.HasPosition || layer.IsExpression);
}

[Fact] public void A_value_set_on_a_use_stays_with_that_use()
{
    layer.Params[0].Value = 2;
    Assert.Equal(new ConstantParam(2), instance.Params["speed"]);
    Assert.False(other.Params.ContainsKey("speed"));
    Assert.Equal(0f, design.Params[0].Default);
}
```

Further tests:
- `Edit_design_from_a_clip_opens_the_designer` (`DesignerTests`): a timeline clip of the design selected, `Timeline.Editor!.EditDesignCommand.Execute(null)` → `Mode == Design`, `Effects.EditedDesign == design`.
- `Palette_fields_inside_a_design_offer_its_palette_parameters`: in the designer a `HeightGradient` layer's `Palettes` contain `Name == "param:glow"` with `ToString() == "parameter: glow"`; selecting it sets `PaletteName == "param:glow"`. Outside a design no such entry.
- `A_missing_design_is_reported`: `_doc.Show` with a clip of `DesignedEffectInstance { DefinitionId = "gone" }`, `_show.Entered()` → `_show.Notice` contains `DesignedEffectInstance.MissingDesign`; the clip's title is "(missing effect)".
- `Adding_a_designed_effect_from_the_library_places_a_linked_clip`: `Timeline.SelectedEffect = design.ToInfo()`, `AddClipCommand` → the clip's content is `DesignedEffectInstance` with `DefinitionId == design.Id`.
- `PresetTests.A_designed_effect_cannot_be_saved_as_a_preset`: exact message; `presets.json` unchanged.
- `BakeTests.A_package_carries_the_designed_effects_of_its_shows`: save a show with one design and one clip using it, `ProjectPackage.Export` → `Import` into a second workspace → the loaded show has the design (same Id, Name, Params) and the clip still points at it.

- [ ] **Step 2: Run to see them fail.** Run: `dotnet test src/LightShow.App.Tests --filter "FullyQualifiedName~DesignerTests|FullyQualifiedName~PresetTests|FullyQualifiedName~BakeTests"`. Expected: compile errors / failures named above.
- [ ] **Step 3: Implement** the interfaces and view above.
- [ ] **Step 4: Run all app tests.** Run: `dotnet test src/LightShow.App.Tests`. Expected: all pass (ball tests with the extracted `ColorValueViewModel` included).
- [ ] **Step 5: Commit** `feat(app): uses of designed effects show only their parameters; palette parameters, notices, presets and packages`.

### Task 5: Expression catalogue and tokens (engine)

**Files:**
- Create: `src/LightShow.Effects/Expressions/ExpressionCatalog.cs`
- Test: `src/LightShow.Effects.Tests/ExpressionCatalogTests.cs` (new)

**Interfaces:**
- Consumes: Task 1 (`ExpressionCompiler.Check`, `ExpressionException.Position`, `ParamScope`, `DesignParam`).
- Produces:
  ```csharp
  public enum ExpressionNameKind { Parameter, Variable, Music, Function, Constant }
  /// Insert: what accepting puts in ("sin(" for a function, else Name). Signature: "clamp(x, lo, hi)" for a function, else Name.
  public sealed record ExpressionName(string Name, ExpressionNameKind Kind, string Signature, string Description, string Insert);
  public enum TokenKind { Number, Variable, Music, Function, Constant, Parameter, Operator, Unknown, Error }
  public readonly record struct ExprToken(int Start, int Length, TokenKind Kind);
  public sealed class ExpressionCatalog
  {
      public static ExpressionCatalog PerLed { get; }     // layer channels and base
      public static ExpressionCatalog Formula { get; }    // formula parameters: t, music, functions, constants
      public static ExpressionCatalog For(bool perLed, IReadOnlyList<DesignParam>? parameters); // + numbers and color channels; palettes are not listed
      public IReadOnlyList<ExpressionName> Names { get; } // kind order Parameter, Variable, Music, Function, Constant; catalogue order within
      public ParamScope? Scope { get; }
      public IReadOnlyList<ExpressionName> Complete(string prefix); // Names whose Name starts with prefix (case ignored), same order
      public IReadOnlyList<ExprToken> Tokenize(string? text);
      public static (int Start, string Prefix) WordAt(string text, int caret);   // back over [A-Za-z0-9.], must start with a letter, else (caret, "")
      public static (string Text, int Caret) Accept(string text, int caret, ExpressionName name); // replaces WordAt's word plus the letters/digits right of the caret with Insert
  }
  ```
- Descriptions, exact (functions also carry their signature): variables `x` "Position across, 0..1 of the bounding box", `y` "Position up, 0..1 of the bounding box", `z` "Position in depth, 0..1 of the bounding box", `r` "Distance from the vertical axis, 0..1", `a` "Angle around the vertical axis, −π..π", `h` "Height, 0 at the bottom to 1 at the top", `i` "Number of the LED along its chain: 0, 1, 2, …", `b` "Value of the base formula for this LED; 0 without one", `t` "Seconds since the effect started"; music `bass`, `mid`, `treble` "Bass / Mid / Treble loudness now, 0..1", `level` "Overall loudness now, 0..1", `beat` "1 on a beat, fading to 0 before the next"; constant `pi` "π = 3.14159…"; functions in this order: `sin(x)` "Sine of x (radians)", `cos(x)` "Cosine of x (radians)", `tan(x)` "Tangent of x (radians)", `abs(x)` "x without its sign", `min(a, b)` "The smaller of a and b", `max(a, b)` "The larger of a and b", `pow(x, y)` "x to the power y; also x ^ y", `sqrt(x)` "Square root of x", `floor(x)` "x rounded down", `frac(x)` "The part of x after the point", `clamp(x, lo, hi)` "x kept between lo and hi", `mix(a, b, t)` "From a (t = 0) to b (t = 1)", `noise(x, y, z)` "Smooth 3D noise, 0..1", `step(edge, x)` "0 below edge, 1 from edge on", `smoothstep(e0, e1, x)` "0 below e0, 1 above e1, smooth between", `atan2(y, x)` "Angle of the point (x, y), −π..π", `hypot(x, y)` "Distance of the point (x, y) from 0". A number parameter: its `Description`, else its `Shown`; a color `tint`: `tint.r` "Red of {Shown}, 0..1", `.g` "Green …", `.b` "Blue …".
- `Tokenize`: numbers (as the compiler reads them), names (dotted, looked up in `Names`: kind → token kind, not found → `Unknown`), `+ - * / % ^ ( ) , < > = !` → `Operator`, anything else → `Error`; then `ExpressionCompiler.Check(text, Scope)` and the token covering `Position` (or the last token when it is at the end) becomes `Error` unless it is `Unknown`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void Every_function_in_the_catalogue_compiles_with_its_arguments()
{
    foreach (var f in ExpressionCatalog.PerLed.Names.Where(n => n.Kind == ExpressionNameKind.Function))
    {
        int arity = f.Signature.Count(ch => ch == ',') + 1;
        Assert.Null(ExpressionCompiler.Check($"{f.Name}({string.Join(",", Enumerable.Repeat("1", arity))})", null));
    }
}

[Fact] public void Every_name_of_the_language_is_listed()
{
    var listed = ExpressionCatalog.PerLed.Names.Select(n => n.Name).ToHashSet();
    Assert.Superset(ExpressionCompiler.ReservedNames.ToHashSet(), listed); // every built-in name is listed
    Assert.Equal(["t"], ExpressionCatalog.Formula.Names.Where(n => n.Kind == ExpressionNameKind.Variable).Select(n => n.Name));
}

[Fact] public void Completion_lists_parameters_first_then_by_kind()
{
    var c = ExpressionCatalog.For(true, [new() { Name = "speed", Description = "How fast" }, new() { Name = "tint", Type = DesignParamType.Color }]);
    Assert.Equal(["speed", "sin", "sqrt", "step", "smoothstep"], c.Complete("s").Select(n => n.Name));
    Assert.Equal(["tint.r", "tint.g", "tint.b"], c.Complete("tint.").Select(n => n.Name));
    Assert.Equal("How fast", c.Names[0].Description);
}

[Fact] public void Accepting_replaces_the_word_at_the_caret()
{
    // sin, speed, tintG: the entries of c (above) named "sin", "speed", "tint.g"
    Assert.Equal((4, "si"), ExpressionCatalog.WordAt("1 + si", 6));
    Assert.Equal(("1 + sin(", 8), ExpressionCatalog.Accept("1 + si", 6, sin));
    Assert.Equal(("a + speed * 2", 9), ExpressionCatalog.Accept("a + sp * 2", 6, speed));
    Assert.Equal(("tint.g", 6), ExpressionCatalog.Accept("tint.", 5, tintG));
}

[Fact] public void Tokens_tell_names_numbers_operators_and_unknown_names_apart()
{
    var kinds = c.Tokenize("sin(t) * speed + foo + 2.5").Select(k => k.Kind);
    Assert.Equal([TokenKind.Function, TokenKind.Operator, TokenKind.Variable, TokenKind.Operator, TokenKind.Operator,
        TokenKind.Parameter, TokenKind.Operator, TokenKind.Unknown, TokenKind.Operator, TokenKind.Number], kinds);
}

[Fact] public void Tokens_mark_where_a_formula_breaks()
{
    var star = ExpressionCatalog.Formula.Tokenize("1 + * 2").Single(k => k.Start == 4);
    Assert.Equal(TokenKind.Error, star.Kind);
    Assert.Equal(TokenKind.Error, ExpressionCatalog.Formula.Tokenize("1 + #").Last().Kind);
}
```

- [ ] **Step 2: Run to see them fail.** Run: `dotnet test src/LightShow.Effects.Tests --filter FullyQualifiedName~ExpressionCatalogTests`. Expected: compile errors.
- [ ] **Step 3: Implement** `ExpressionCatalog.cs`.
- [ ] **Step 4: Run all engine tests.** Run: `dotnet test src/LightShow.Effects.Tests`. Expected: all pass.
- [ ] **Step 5: Commit** `feat(effects): expression catalogue with descriptions, completion and tokens`.

### Task 6: Expression box: highlighting and completion in every formula field

**Files:**
- Create: `src/LightShow.App/Controls/ExpressionBox.cs` (`ExpressionBox : TextBox`, `ExpressionPresenter : TextPresenter`)
- Modify: `src/LightShow.App/App.axaml` (`ControlTheme` for `c:ExpressionBox`: a copy of the Fluent 12.2.2 `TextBox` template with `PART_TextPresenter` as `c:ExpressionPresenter`; token brushes in `ThemeDictionaries` Light/Dark; completion list item look)
- Modify: `src/LightShow.App/Pages/LayerEditorView.axaml` (Base, Channel1-3), `src/LightShow.App/Pages/ParamEditorView.axaml` (Formula), `src/LightShow.App/Pages/EffectEditorParts.cs` (`LayerViewModel.ChannelCatalog`, `ParamViewModel.FormulaCatalog`/`Scope`, `FormulaHint`)
- Test: `src/LightShow.App.Tests/ExpressionBoxTests.cs` (new)

**Interfaces:**
- Consumes: Task 5 `ExpressionCatalog`, `ExprToken`, `TokenKind`; Task 3 `EditorContext.Design`; Task 1 `ExpressionParam.ErrorIn`.
- Produces, `ExpressionBox`:
  - `public static readonly StyledProperty<ExpressionCatalog?> CatalogProperty` (null = `ExpressionCatalog.Formula`); `AcceptsReturn = false`, `TextWrapping = NoWrap`, class `mono`.
  - `public bool IsCompletionOpen { get; }`, `public IReadOnlyList<ExpressionName> Completions { get; }`, `public ExpressionName? SelectedCompletion { get; }` (for tests).
  - Opens after typed text whose `WordAt` prefix is not empty and has matches (and is not exactly the single match); Ctrl+Space opens with every name (selection on the first that matches the word at the caret) and the space it may also type is swallowed; Up/Down move; Enter and Tab accept (`ExpressionCatalog.Accept`, then `Text`/`CaretIndex`); Esc closes. All four only while open, and then `Handled`. Closes on focus loss and when no name matches.
  - Popup: `Popup` (placement bottom, `PlacementTarget` the box, max height 220, width 320) with a `ListBox` of rows: `Signature` in mono SemiBold, `Description` in the secondary color, one line, trimmed.
- Produces, `ExpressionPresenter.CreateTextLayout()`: without preedit text and password char, a `TextLayout` over `Text` with the presenter's typeface, size, foreground, alignment, wrapping, letter spacing and line height, and one `ValueSpan<TextRunProperties>` per token whose kind has a brush (`ExprNumberBrush`, `ExprVariableBrush`, `ExprMusicBrush`, `ExprFunctionBrush`, `ExprParameterBrush`, `ExprConstantBrush`, `ExprErrorBrush` for `Unknown` and `Error`, with an underline); operators keep the foreground. Otherwise `base.CreateTextLayout()`. Tokens are recomputed when `Text` or the box's catalogue changes (`InvalidateTextLayout`).
- Brushes: Light — number `#B35C00`, variable `#0063B1`, music `#8E3FB0`, function `#00796B`, parameter `#C2185B`, constant `#B35C00`, error `#D32F2F`; Dark — `#FFB74D`, `#64B5F6`, `#CE93D8`, `#4DB6AC`, `#F48FB1`, `#FFB74D`, `#EF5350`.
- Produces: `LayerViewModel.ChannelCatalog => ExpressionCatalog.For(true, _ctx.Design?.Params)`; `ParamViewModel.FormulaCatalog { get; init; }` (default `ExpressionCatalog.Formula`; `LayerViewModel` passes `For(false, _ctx.Design?.Params)` and `Scope = _ctx.Design?.Scope` for inner effects of a design; `FormulaError` uses `ErrorIn(Scope)`); `LayerViewModel` calls `ExpressionEffect.UseScope(_ctx.Design?.Scope)` when built so `Error1..3`/`BaseError` match. `FormulaHint` ends with "Ctrl+Space lists every name." (the `c:Help` beside the formula shows it).

- [ ] **Step 1: Write the failing tests** (`ExpressionBoxTests`; a `Window` holding `new ExpressionBox { Catalog = ExpressionCatalog.PerLed }`, focused)

```csharp
[AvaloniaFact] public void Typing_a_name_opens_matching_completions()
{
    window.KeyTextInput("s");
    Assert.True(box.IsCompletionOpen);
    Assert.Equal("sin", box.Completions[0].Name);
    window.KeyTextInput("q");
    Assert.Equal(["sqrt"], box.Completions.Select(n => n.Name));
}

[AvaloniaFact] public void Ctrl_space_lists_every_name_with_its_description()
{
    window.KeyPressQwerty(PhysicalKey.Space, RawInputModifiers.Control);
    Assert.Equal(ExpressionCatalog.PerLed.Names.Count, box.Completions.Count);
    Assert.Equal("", box.Text ?? "");
    Assert.Contains(PopupTexts(), s => s == "Seconds since the effect started");
}

[AvaloniaFact] public void Enter_or_tab_accepts_and_escape_closes()
{
    window.KeyTextInput("sm");
    window.KeyPressQwerty(PhysicalKey.Enter, RawInputModifiers.None);
    Assert.Equal(("smoothstep(", 11), (box.Text, box.CaretIndex));
    Assert.False(box.IsCompletionOpen);
    window.KeyTextInput("b");                           // opens: b, bass, beat
    window.KeyPressQwerty(PhysicalKey.Escape, RawInputModifiers.None);
    Assert.False(box.IsCompletionOpen);
    Assert.Equal("smoothstep(b", box.Text);
}
```

Further tests, same file:
- `Arrows_move_through_the_list`: "s", Down → `SelectedCompletion.Name == "sqrt"`, Tab → `Text == "sqrt("`.
- `Keys_work_as_usual_while_no_completion_is_open`: Text "1 + 2", caret at end, popup closed: Enter leaves the text as is, Esc is not handled by the box (`KeyEventArgs.Handled` false on a `KeyDown` handler of the window), Left moves the caret. On `ShowView` (pattern of `ShowTests.Show_keys_move_the_playhead_only_outside_text_boxes`) Space typed into a channel box adds a space and the playhead stays.
- `The_box_colors_each_kind`: `Text = "sin(t) + foo"`; the presenter's `TextLayout` runs over 0..3 have the `ExprFunctionBrush` foreground and over 9..12 the `ExprErrorBrush` foreground with an underline.
- `Every_formula_field_is_an_expression_box`: `LayerEditorView` over an `ExpressionEffect` layer has 4 `ExpressionBox` (Base, Channel1-3) and no other `TextBox` bound to them; `ParamEditorView` over a formula param has 1.
- `Inside_a_design_completions_include_its_parameters`: designer open with parameter `glow`, an `ExpressionEffect` layer selected → its Channel1 box's `Catalog.Complete("gl")` is `["glow"]` and `Error1` is null for `"glow"`; outside a design, `"glow"` is red (`Unknown` token) and `Error1 == "Unknown variable 'glow' at position 0."`.
- `Screenshot_of_the_completion_popup` (`LIGHTSHOW_RENDER=1`): the Show screen in the designer of Task 3's screenshot, channel box with "sin(t) * sp" and the popup open after Ctrl+Space; writes `.superpowers/sdd/2026-12-22-designed-effects/completion.png`.

- [ ] **Step 2: Run to see them fail.** Run: `dotnet test src/LightShow.App.Tests --filter FullyQualifiedName~ExpressionBoxTests`. Expected: compile errors.
- [ ] **Step 3: Implement** the control, theme, brushes and the view model properties; swap the five `TextBox Classes="mono"` formula fields for `c:ExpressionBox` with `Catalog` bound. The group-copy override editors (`OverrideViewModel`) and the uses' own formula values use `ParamEditorView` too, so they get the box with the default formula catalogue.
- [ ] **Step 4: Run everything.** Run: `dotnet build src/LightShow.App.Desktop` (0 warnings), `dotnet test src/LightShow.Effects.Tests`, `dotnet test src/LightShow.App.Tests`. Expected: all pass. Run the two screenshot tests with `LIGHTSHOW_RENDER=1` and look at both images.
- [ ] **Step 5: Commit** `feat(app): expression box with syntax highlighting and completion in every formula field`.

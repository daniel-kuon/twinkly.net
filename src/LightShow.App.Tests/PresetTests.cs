using LightShow.App.Pages;
using LightShow.Effects;

namespace LightShow.App.Tests;

public sealed class PresetTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lightshow-presets-" + Guid.NewGuid().ToString("N"));
    private readonly Workspace _ws;

    public PresetTests() => _ws = Workspace.Open(_root);

    public void Dispose()
    {
        try { Directory.Delete(_root, true); }
        catch (IOException) { }
    }

    private static Chase FastChase(float speed)
    {
        var chase = new Chase { PaletteName = "Ice" };
        chase.Params["speed"] = new ConstantParam(speed);
        chase.Params["spacing"] = new KeyframeParam([new Keyframe(0, 5), new Keyframe(2, 30)]);
        return chase;
    }

    [Fact]
    public void A_saved_preset_comes_back_after_a_restart_with_all_its_settings_and_each_use_is_its_own_copy()
    {
        var info = _ws.Presets.Save("  Fast ice chase ", FastChase(40));
        Assert.Equal(("Fast ice chase", PresetLibrary.Family, "Chase with saved settings."), (info.DisplayName, info.Family, info.Description));

        var again = new PresetLibrary(_ws.PresetsPath).All.Single(); // as the next start of the app reads it
        var a = Assert.IsType<Chase>(again.Create());
        var b = again.Create();
        Assert.NotSame(a, b);
        Assert.Equal("Ice", a.PaletteName);
        Assert.Equal(new ConstantParam(40), a.Params["speed"]);
        Assert.Equal([new Keyframe(0, 5), new Keyframe(2, 30)], ((KeyframeParam)a.Params["spacing"]).Keys);
        a.Params["speed"] = new ConstantParam(1); // changing a placed copy leaves the preset alone
        Assert.Equal(new ConstantParam(40), again.Create().Params["speed"]);
    }

    [Fact]
    public void Saving_under_a_taken_name_replaces_that_preset_in_place()
    {
        _ws.Presets.Save("one", new Solid());
        _ws.Presets.Save("two", FastChase(10));
        _ws.Presets.Save("ONE", FastChase(60));

        Assert.Equal(["ONE", "two"], _ws.Presets.All.Select(i => i.DisplayName));
        Assert.Equal(new ConstantParam(60), _ws.Presets.All[0].Create().Params["speed"]);
        Assert.True(_ws.Presets.Delete("one"));
        Assert.False(_ws.Presets.Delete("one"));
        Assert.Equal(["two"], new PresetLibrary(_ws.PresetsPath).All.Select(i => i.DisplayName));
    }

    [Fact]
    public void No_name_a_long_name_and_a_group_copy_are_refused()
    {
        Assert.Throws<ArgumentException>(() => _ws.Presets.Save("  ", new Solid()));
        Assert.Throws<ArgumentException>(() => _ws.Presets.Save(new string('x', PresetLibrary.MaxNameLength + 1), new Solid()));
        Assert.Throws<ArgumentException>(() => _ws.Presets.Save("group", new GroupInstanceEffect { DefinitionId = "g" }));
        Assert.Empty(_ws.Presets.All);
        Assert.False(File.Exists(_ws.PresetsPath));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{"Version":1,"Presets":[{"Name":"x","Effect":{"$type":"noSuchEffect"}}]}""")]
    [InlineData("""{"Version":99,"Presets":[]}""")]
    [InlineData("""{"Version":1,"Presets":[{"Name":"x","Effect":{"$type":"solid"}},{"Name":"X ","Effect":{"$type":"solid"}}]}""")]
    public void An_unreadable_presets_file_is_reported_and_never_saved_over(string content)
    {
        File.WriteAllText(_ws.PresetsPath, content);
        var presets = new PresetLibrary(_ws.PresetsPath);

        Assert.NotNull(presets.LoadError);
        Assert.Empty(presets.All);
        Assert.Throws<InvalidOperationException>(() => presets.Save("new", new Solid()));
        Assert.Equal(content, File.ReadAllText(_ws.PresetsPath));
        var library = new EffectLibraryViewModel(_ => { }, _ => { }, presets, () => new Solid());
        Assert.StartsWith("Presets could not be read", library.PresetStatus);
        library.PresetName = "new";
        library.SavePresetCommand.Execute(null);
        Assert.Contains("nothing is saved over it", library.PresetStatus);
        Assert.Equal(content, File.ReadAllText(_ws.PresetsPath));
    }

    [Fact]
    public void A_preset_picked_on_one_screen_follows_an_update_or_delete_made_on_the_other()
    {
        EffectInfo? timelinePick = null;
        _ws.Presets.Save("Mine", FastChase(10));
        var timeline = new EffectLibraryViewModel(i => timelinePick = i, _ => { }, _ws.Presets, () => null);
        var effects = new EffectLibraryViewModel(_ => { }, _ => { }, _ws.Presets, () => FastChase(70));
        timeline.Selected = timeline.Items[0];

        effects.PresetName = "mine";
        effects.SavePresetCommand.Execute(null);
        Assert.Same(_ws.Presets.All.Single(), timelinePick);
        Assert.Equal(new ConstantParam(70), timelinePick!.Create().Params["speed"]);
        Assert.Same(timelinePick, timeline.Selected!.Info);

        _ws.Presets.Delete("mine");
        Assert.Equal("chase", timelinePick.TypeName); // the built-in effect it was made from
        Assert.Equal("chase", timeline.Selected!.Info.TypeName);
    }

    [Fact]
    public void The_effect_lists_of_both_screens_show_a_saved_preset_first_and_delete_asks_once()
    {
        Effect? current = null;
        EffectInfo? picked = null;
        var effects = new EffectLibraryViewModel(i => picked = i, _ => { }, _ws.Presets, () => current);
        var timeline = new EffectLibraryViewModel(_ => { }, _ => { }, _ws.Presets, () => null);
        Assert.True(effects.CanSavePresets);

        effects.PresetName = "Mine";
        effects.SavePresetCommand.Execute(null);
        Assert.Equal("Select the layer or clip to save first.", effects.PresetStatus);
        Assert.Empty(_ws.Presets.All);

        current = FastChase(25);
        effects.SavePresetCommand.Execute(null);
        Assert.Equal("Saved as preset 'Mine'.", effects.PresetStatus);
        foreach (var list in new[] { effects, timeline })
        {
            Assert.Equal(("Mine", PresetLibrary.Family), (list.Items[0].Name, list.Items[0].FamilyHeader));
            Assert.True(list.Items[0].IsPreset);
            Assert.Equal(EffectRegistry.All[0].Family, list.Items[1].FamilyHeader);
        }
        Assert.Same(effects.Items[0].Info, effects.Selected!.Info);
        Assert.Same(effects.Items[0].Info, picked); // the screen adds the preset from now on

        effects.Search = "mine";
        Assert.Equal(["Mine"], effects.Items.Select(i => i.Name));
        effects.Search = "";

        current = FastChase(90);
        effects.SavePresetCommand.Execute(null);
        Assert.Equal("Preset 'Mine' updated.", effects.PresetStatus);
        Assert.Equal(new ConstantParam(90), timeline.Items[0].Info.Create().Params["speed"]);

        timeline.Selected = timeline.Items[0];
        Assert.Equal("Mine", timeline.PresetName);
        timeline.DeletePresetCommand.Execute(null);
        Assert.Single(_ws.Presets.All); // asked first
        timeline.Selected = timeline.Items[1];
        Assert.Null(timeline.PresetStatus); // the question went with the selection
        timeline.Selected = timeline.Items[0];
        timeline.DeletePresetCommand.Execute(null);
        Assert.Single(_ws.Presets.All); // asked again
        timeline.DeletePresetCommand.Execute(null);
        Assert.Empty(_ws.Presets.All);
        Assert.False(effects.Items[0].IsPreset);
        Assert.False(timeline.DeletePresetCommand.CanExecute(null));
    }

    [Fact]
    public void A_designed_effect_cannot_be_saved_as_a_preset()
    {
        _ws.Presets.Save("one", new Solid());
        string before = File.ReadAllText(_ws.PresetsPath);
        var e = Assert.Throws<ArgumentException>(() => _ws.Presets.Save("mine", new DesignedEffectInstance { DefinitionId = "abc" }));
        Assert.Equal("A designed effect lives in its show, so it cannot be a preset.", e.Message);
        Assert.Equal(before, File.ReadAllText(_ws.PresetsPath));
        Assert.Equal(["one"], _ws.Presets.All.Select(i => i.DisplayName));
    }
}

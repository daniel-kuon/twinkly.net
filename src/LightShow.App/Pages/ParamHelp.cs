namespace LightShow.App.Pages;

/// <summary>What each effect parameter does, for the "?" beside it.</summary>
public static class ParamHelp
{
    private static readonly Dictionary<string, string> Texts = new()
    {
        ["amount"] = "How much each LED takes on of its neighbors: 0 is unchanged, 1 is their average.",
        ["arms"] = "How many bands wind around the installation.",
        ["beams"] = "How many beams turn, evenly spaced.",
        ["bounce"] = "The share of its speed a particle keeps after hitting the floor: 0 to 1.",
        ["brightness"] = "How bright it is: 0 is off, 1 is full.",
        ["colorSpeed"] = "How fast the colors run through the palette, in palette lengths per second.",
        ["count"] = "How many there are at once.",
        ["decay"] = "The share of the brightness left after one second: 0 to 1.",
        ["density"] = "How many LEDs are lit at once: 0 is none, 1 is the most.",
        ["duration"] = "How long one glint or pop lasts, in seconds.",
        ["duty"] = "The lit share of each flash: 0 to 1.",
        ["floor"] = "The brightness between beats: 0 to 1.",
        ["frequency"] = "How many waves fit across the installation.",
        ["gain"] = "How strongly the music drives it: 1 is as measured.",
        ["gravity"] = "How fast the particles speed up downwards, in m/s².",
        ["height"] = "How far up the flames reach: 0 to 1 of the installation's height.",
        ["inner"] = "The radius of the hole in the middle: 0 is a full ball.",
        ["lifetime"] = "How long a particle takes to fade out, in seconds.",
        ["min"] = "The brightness at the dimmest point: 0 to 1.",
        ["period"] = "How long one round takes, in seconds.",
        ["radius"] = "How far it reaches from its center.",
        ["rate"] = "How often it happens, per second.",
        ["saturation"] = "How strong the colors are: 0 is white, 1 is full color.",
        ["scale"] = "How many columns, clouds or flames fit across the installation.",
        ["size"] = "How big each one gets.",
        ["softness"] = "How gradually the edge fades: 0 is a hard edge.",
        ["spacing"] = "The distance from one comet to the next, in LEDs.",
        ["speed"] = "How fast it moves or repeats, per second.",
        ["spin"] = "How fast the particles turn around the middle, in radians per second.",
        ["stretch"] = "How much of the palette spans the height.",
        ["tail"] = "The length of the tail, as a share of the height.",
        ["threshold"] = "The brightness above which an LED sheds particles: 0 to 1.",
        ["twist"] = "How far the color shifts from bottom to top, in turns.",
        ["twists"] = "How many turns each band makes from bottom to top.",
        ["vx"] = "How fast the particles move to the right, in m/s.",
        ["vy"] = "How fast the particles move up, in m/s.",
        ["vz"] = "How fast the particles move to the back, in m/s.",
        ["width"] = "How wide the lit band, shell or beam is.",
        ["x"] = "Where the center is from left to right.",
        ["y"] = "How high the center is.",
        ["z"] = "Where the center is from front to back.",
    };

    /// <summary>The sentence for a parameter by the name it is shown with ("x", or "Ball 2 x"); null for one that is not known.</summary>
    public static string? For(string label) => Texts.GetValueOrDefault(label[(label.LastIndexOf(' ') + 1)..]);
}

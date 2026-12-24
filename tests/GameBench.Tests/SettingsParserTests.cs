using System.Text;
using GameBench.Core.Settings;

namespace GameBench.Tests;

public class SettingsParserTests
{
    private static ParsedSettings Parse(string text, SettingsFormat format) => SettingsParsers.Parse(Encoding.UTF8.GetBytes(text), format);

    private static string? Value(ParsedSettings p, string key, string section = "") =>
        p.Entries.LastOrDefault(e => e.Key == key && e.Section == section)?.Value;

    [Fact]
    public void Ini()
    {
        var p = Parse("; comment\r\n[ScalabilityGroups]\r\nsg.ShadowQuality=2\r\n+Array=(a)\r\n[/Script/Engine.GameUserSettings]\r\nResolutionSizeX=2560\r\nName=\"x\"\r\n",
            SettingsFormat.Ini);
        Assert.Equal(SettingsFileStatus.Read, p.Status);
        Assert.Equal("2", Value(p, "sg.ShadowQuality", "ScalabilityGroups"));
        Assert.Equal("2560", Value(p, "ResolutionSizeX", "/Script/Engine.GameUserSettings"));
        Assert.Equal("x", Value(p, "Name", "/Script/Engine.GameUserSettings"));
        Assert.Equal(3, p.Entries.Count);
    }

    [Fact]
    public void ValveKeyValuesWithSectionsAndATrailingNul()
    {
        var p = Parse("\"VideoConfig\"\n{\n\t\"setting.fullscreen\"\t\"1\" // c\n\t\"setting.mat_picmip\"  \"0\"\n}\n\0", SettingsFormat.KeyValues);
        Assert.Equal(SettingsFileStatus.Read, p.Status);
        Assert.Equal("1", Value(p, "setting.fullscreen", "VideoConfig"));
        Assert.Equal("0", Value(p, "setting.mat_picmip", "VideoConfig"));
    }

    [Fact]
    public void CvarsForSourceIdTechAndFrostbite()
    {
        var p = Parse("// c\nbind \"w\" \"+forward\"\nseta r_swapInterval \"1\"\nr_mode \"-2\"\ngfx_nvnUseLowLatency \"1\" // on\nGstRender.ResolutionWidth 2560 \nGstRender.FrameRateLimit 240.000000\n",
            SettingsFormat.Cvar);
        Assert.Equal("1", Value(p, "r_swapInterval"));
        Assert.Equal("-2", Value(p, "r_mode"));
        Assert.Equal("1", Value(p, "gfx_nvnUseLowLatency"));
        Assert.Equal("2560", Value(p, "GstRender.ResolutionWidth"));
        Assert.Equal("240.000000", Value(p, "GstRender.FrameRateLimit"));
        Assert.DoesNotContain(p.Entries, e => e.Key is "bind" or "w");
    }

    [Fact]
    public void JsonIsFlattenedAndArraysAreIgnored()
    {
        var p = Parse("{\"DisplayVSync\": true, \"Video\": {\"Width\": 1920}, \"recent\": [\"a\"], /*c*/ }", SettingsFormat.Json);
        Assert.Equal("true", Value(p, "DisplayVSync"));
        Assert.Equal("1920", Value(p, "Width", "Video"));
        Assert.Equal(2, p.Entries.Count);
    }

    [Fact]
    public void Xml()
    {
        var p = Parse("<?xml version=\"1.0\"?><Settings><graphics><ShadowQuality value=\"2\"/><Width>1920</Width><Res x=\"1\" y=\"2\"/></graphics></Settings>",
            SettingsFormat.Xml);
        Assert.Equal("2", Value(p, "ShadowQuality", "Settings.graphics"));
        Assert.Equal("1920", Value(p, "Width", "Settings.graphics"));
        Assert.Equal("2", Value(p, "y", "Settings.graphics.Res"));
    }

    [Fact]
    public void XmlDoctypeIsRefused() =>
        Assert.Equal(SettingsFileStatus.UnknownFormat, Parse("<!DOCTYPE a [<!ENTITY x SYSTEM \"file:///c:/x\">]><a><b>&x;</b></a>", SettingsFormat.Xml).Status);

    [Fact]
    public void Lua()
    {
        var p = Parse("-- c\nreturn {\n  ShadowQuality = 2,\n  [\"Vsync\"] = \"on\", -- c\n  Video = {\n    Width = 1920,\n  },\n}\n", SettingsFormat.Lua);
        Assert.Equal("2", Value(p, "ShadowQuality"));
        Assert.Equal("on", Value(p, "Vsync"));
        Assert.Equal("1920", Value(p, "Width", "Video"));
    }

    [Theory]
    [InlineData(SettingsFormat.Ini)]
    [InlineData(SettingsFormat.KeyValues)]
    [InlineData(SettingsFormat.Cvar)]
    [InlineData(SettingsFormat.Json)]
    [InlineData(SettingsFormat.Xml)]
    [InlineData(SettingsFormat.Lua)]
    public void BinaryAndNonsenseAreUnreadableNeverGuessed(SettingsFormat format)
    {
        var binary = SettingsParsers.Parse(new byte[] { 0x47, 0x56, 0x41, 0x53, 0, 1, 2, 3, 0, 9 }, format);
        Assert.Equal(SettingsFileStatus.Binary, binary.Status);
        var nonsense = Parse("%%%\n@@@ ###\n}{ ][\n<<<\n", format);
        Assert.Equal(SettingsFileStatus.UnknownFormat, nonsense.Status);
        Assert.Empty(nonsense.Entries);
    }

    [Fact]
    public void Utf16IsRead()
    {
        var bytes = Encoding.Unicode.GetPreamble().Concat(Encoding.Unicode.GetBytes("[Display]\r\nMode=1\r\n")).ToArray();
        Assert.Equal("1", Value(SettingsParsers.Parse(bytes, SettingsFormat.Ini), "Mode", "Display"));
    }

    [Fact]
    public void Limits()
    {
        var text = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Range(0, 100).Select(i => $"r_{i} 1\n")));
        Assert.Equal(SettingsFileStatus.TooLarge, SettingsParsers.Parse(text, SettingsFormat.Cvar, new ParseLimits(MaxBytes: 10)).Status);
        Assert.Equal(SettingsFileStatus.TooSlow, SettingsParsers.Parse(text, SettingsFormat.Cvar, new ParseLimits(MaxKeys: 10)).Status);
        Assert.Equal(SettingsFileStatus.TooSlow, SettingsParsers.Parse(text, SettingsFormat.Cvar, new ParseLimits(MaxMilliseconds: -1)).Status);
        var deep = string.Concat(Enumerable.Repeat("{\"a\":", 40)) + "1" + new string('}', 40);
        Assert.Equal(SettingsFileStatus.UnknownFormat, Parse(deep, SettingsFormat.Json).Status);
    }
}

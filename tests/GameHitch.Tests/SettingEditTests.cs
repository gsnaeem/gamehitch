using System.Text;
using GameHitch.Core.Settings;
using GameHitch.Core.Settings.Changes;
using GameHitch.Core.Settings.Tuning;

namespace GameHitch.Tests;

/// <summary>The pure part of changing a setting: one value spliced into a file's bytes, and nothing else.</summary>
public class SettingEditTests
{
    private static Encoding Codec(string name) => name switch
    {
        "utf8" => new UTF8Encoding(false), "utf8bom" => new UTF8Encoding(true),
        "utf16le" => new UnicodeEncoding(false, true), _ => new UnicodeEncoding(true, true),
    };

    private static byte[] Bytes(string text, string codec = "utf8") => Codec(codec).GetPreamble().Concat(Codec(codec).GetBytes(text)).ToArray();

    public static TheoryData<string, string> Encodings()
    {
        var data = new TheoryData<string, string>();
        foreach (var codec in new[] { "utf8", "utf8bom", "utf16le", "utf16be" })
            foreach (var newline in new[] { "\r\n", "\n", "\r" })
                data.Add(codec, newline);
        return data;
    }

    [Theory]
    [MemberData(nameof(Encodings))]
    public void OnlyTheValuesBytesChange(string codec, string nl)
    {
        // Text before and after that takes more than one byte, odd spacing, a comment, no final line break, a terminator.
        string File(string v) => string.Join(nl, "; Größe 中 🎮", "[Other]", "Shadow=9", "", "[Video]", $"  Shadow =  {v}   ", "Name=\"Zoë\"", "// end") + "\0";

        var (problem, result) = SettingEdit.Replace(Bytes(File("3"), codec), SettingsFormat.Ini, "video", "shadow", "3", "10");

        Assert.Equal(EditProblem.None, problem);
        Assert.Equal(Bytes(File("10"), codec), result);
        Assert.Equal(Bytes(File("3"), codec), SettingEdit.Replace(result!, SettingsFormat.Ini, "Video", "Shadow", "10", "3").Bytes);
    }

    [Theory]
    [InlineData(SettingsFormat.Ini, "[A]\r\nK=\"Low\"\r\n", "A", "K", "Low", "Very High", "[A]\r\nK=\"Very High\"\r\n")]
    [InlineData(SettingsFormat.KeyValues, "\"cfg\"\n{\n\t\"setting.shadow\"\t\t\"2\" // note\n}\n", "cfg", "setting.shadow", "2", "0", "\"cfg\"\n{\n\t\"setting.shadow\"\t\t\"0\" // note\n}\n")]
    [InlineData(SettingsFormat.KeyValues, "cfg { shadow 2 }", "cfg", "shadow", "2", "0", "cfg { shadow 0 }")]
    [InlineData(SettingsFormat.Cvar, "// x\nbind \"f\" \"toggle r_shadows\"\nseta r_shadows \"2\" // keep\n", "", "r_shadows", "2", "1", "// x\nbind \"f\" \"toggle r_shadows\"\nseta r_shadows \"1\" // keep\n")]
    [InlineData(SettingsFormat.Cvar, "GstRender.Shadow   3   // keep\r\nOther 1\r\n", "", "GstRender.Shadow", "3", "0", "GstRender.Shadow   0   // keep\r\nOther 1\r\n")]
    [InlineData(SettingsFormat.Json, "{ /* é */ \"g\": { \"Shadow\": 3, }, \"list\": [ {\"Shadow\": 1} ] }", "g", "Shadow", "3", "1", "{ /* é */ \"g\": { \"Shadow\": 1, }, \"list\": [ {\"Shadow\": 1} ] }")]
    [InlineData(SettingsFormat.Json, "{\"VSync\": true, \"É\": \"中\"}", "", "VSync", "true", "false", "{\"VSync\": false, \"É\": \"中\"}")]
    [InlineData(SettingsFormat.Json, "{\"É\": \"中\", \"Quality\": \"High\"}", "", "Quality", "High", "Low", "{\"É\": \"中\", \"Quality\": \"Low\"}")]
    public void EachFormatChangesOnlyTheValue(SettingsFormat format, string file, string section, string key, string old, string next, string expected)
    {
        var (problem, result) = SettingEdit.Replace(Bytes(file), format, section, key, old, next);
        Assert.Equal(EditProblem.None, problem);
        Assert.Equal(expected, Encoding.UTF8.GetString(result!));
    }

    [Theory]
    [InlineData(SettingsFormat.Ini, "[A]\nK=1\n[B]\nx=2\n[A]\nk=2\n", "A", "K", EditProblem.NotOnce)]
    [InlineData(SettingsFormat.Ini, "[A]\nK=1\n+K=2\n", "A", "K", EditProblem.NotOnce)]
    [InlineData(SettingsFormat.Ini, "[A]\nX=a \\\nK=1\n", "A", "K", EditProblem.NotOnce)]
    [InlineData(SettingsFormat.Ini, "[A] ; note\nK=1\n", "A", "K", EditProblem.UnsupportedFile)]
    [InlineData(SettingsFormat.Ini, "[A]\nK=1 ; keep me\n", "A", "K", EditProblem.NotSimple)]
    [InlineData(SettingsFormat.Ini, "[A]\nK=\n", "A", "K", EditProblem.NotSimple)]
    [InlineData(SettingsFormat.Ini, "[B]\nK=1\n", "A", "K", EditProblem.Missing)]
    [InlineData(SettingsFormat.KeyValues, "a { k 1 k 2 }", "a", "k", EditProblem.NotOnce)]
    [InlineData(SettingsFormat.KeyValues, "a { \"k\" \"1\" \"p\" \"c:\\\" }", "a", "k", EditProblem.UnsupportedFile)]
    [InlineData(SettingsFormat.KeyValues, "a { \"k\" \"1\" ", "a", "k", EditProblem.UnsupportedFile)]
    [InlineData(SettingsFormat.KeyValues, "a { \"k\" \"1\" \"open\n }", "a", "k", EditProblem.UnsupportedFile)]
    [InlineData(SettingsFormat.Cvar, "r_a 1\nr_b 1; r_a 2\n", "", "r_a", EditProblem.NotOnce)]
    [InlineData(SettingsFormat.Cvar, "r_a 1\nunbindall; r_a 2\n", "", "r_a", EditProblem.NotOnce)]
    [InlineData(SettingsFormat.Cvar, "r_a 1\nr_a=2\n", "", "r_a", EditProblem.NotOnce)]
    [InlineData(SettingsFormat.Cvar, "r_a \"1\n", "", "r_a", EditProblem.NotOnce)]
    [InlineData(SettingsFormat.Cvar, "r_a 1 2\n", "", "r_a", EditProblem.NotSimple)]
    [InlineData(SettingsFormat.Json, "{\"k\":1,\"K\":2}", "", "k", EditProblem.NotOnce)]
    [InlineData(SettingsFormat.Json, "{\"a.b\":{\"k\":1},\"a\":{\"b\":{\"k\":2}}}", "a.b", "k", EditProblem.NotOnce)]
    [InlineData(SettingsFormat.Json, "{\"k\":\"a\\u0041\"}", "", "k", EditProblem.NotOnce)]
    [InlineData(SettingsFormat.Json, "{\"k\":null}", "", "k", EditProblem.NotOnce)]
    [InlineData(SettingsFormat.Json, "{\"k\":1", "", "k", EditProblem.UnsupportedFile)]
    [InlineData(SettingsFormat.Xml, "<a><k>1</k></a>", "a", "k", EditProblem.UnsupportedFile)]
    [InlineData(SettingsFormat.Lua, "k = 1\n", "", "k", EditProblem.UnsupportedFile)]
    [InlineData(SettingsFormat.UnityPrefs, "k=1\n", "", "k", EditProblem.UnsupportedFile)]
    public void AnythingUnclearIsLeftAlone(SettingsFormat format, string file, string section, string key, EditProblem expected)
    {
        Assert.Equal(expected, SettingEdit.Read(Bytes(file), format, section, key).Problem);
        Assert.Null(SettingEdit.Replace(Bytes(file), format, section, key, "1", "0").Bytes);
    }

    [Fact]
    public void FilesThatWouldNotEncodeBackAreLeftAlone()
    {
        var ansi = Encoding.Latin1.GetBytes("[A]\nK=1\nN=Zoë\n");                    // not valid UTF-8
        var noMark = Encoding.Unicode.GetBytes("[A]\nK=1\n");
        var odd = Bytes("[A]\nK=1\n", "utf16le").Append((byte)0x41).ToArray();
        var binary = Bytes("[A]\nK=1\n").Concat(new byte[] { 0, 1, 2, 0, 65 }).ToArray();
        var utf32 = Encoding.UTF32.GetPreamble().Concat(Encoding.UTF32.GetBytes("[A]\nK=1\n")).ToArray();
        var huge = Bytes("[A]\nK=1\n" + new string(';', SettingEdit.MaxBytes));
        foreach (var bytes in new[] { ansi, noMark, odd, binary, utf32, huge })
            Assert.Equal(EditProblem.UnsupportedFile, SettingEdit.Replace(bytes, SettingsFormat.Ini, "A", "K", "1", "0").Problem);
    }

    [Theory]
    [InlineData("1\nX=2")]
    [InlineData("1\r")]
    [InlineData("1\"")]
    [InlineData("1 //")]
    [InlineData("1;")]
    [InlineData("")]
    [InlineData(" 1")]
    [InlineData("1 2")]
    [InlineData("a\\")]
    public void ANewValueCannotReshapeTheFile(string value) =>
        Assert.Equal(EditProblem.NotSimple, SettingEdit.Replace(Bytes("[A]\nK=1\n"), SettingsFormat.Ini, "A", "K", "1", value).Problem);

    [Theory]
    [InlineData("{\"k\": 3}", "\"x\"")]
    [InlineData("{\"k\": 3}", "true")]
    [InlineData("{\"k\": 3}", "03")]
    [InlineData("{\"k\": true}", "1")]
    public void AJsonValueKeepsItsType(string file, string value)
    {
        var old = SettingEdit.Read(Bytes(file), SettingsFormat.Json, "", "k").Value!.Raw;
        Assert.Equal(EditProblem.NotSimple, SettingEdit.Replace(Bytes(file), SettingsFormat.Json, "", "k", old, value).Problem);
    }

    [Fact]
    public void AnotherValueThanExpectedIsNotOverwritten() =>
        Assert.Equal(EditProblem.Differs, SettingEdit.Replace(Bytes("[A]\nK=2\n"), SettingsFormat.Ini, "A", "K", "1", "0").Problem);

    [Fact]
    public void ASecondDifferenceIsNoticed()
    {
        var before = Bytes("[A]\nK=1\nL=1\n");
        Assert.True(SettingEdit.OnlyChange(before, Bytes("[A]\nK=0\nL=1\n"), SettingsFormat.Ini, "A", "K", "1", "0"));
        foreach (var after in new[] { "[A]\nK=0\nL=0\n", "[A]\nK=0\n", "[A]\nK=0\nL=1\nM=1\n", "[A]\nK=1\nL=0\n", "[B]\nK=0\nL=1\n" })
            Assert.False(SettingEdit.OnlyChange(before, Bytes(after), SettingsFormat.Ini, "A", "K", "1", "0"), after);
    }

    private static TuningEntry Entry(double? min = null, double? max = null, params string[] values) => new(
        "x", "A", "K", "Thing", values.Select(v => new TuningValue(v, "level " + v)).ToList(), Affects.Graphics, Rating.Low, Rating.Low, 0.1, "test", min, max);

    [Theory]
    [InlineData("2", "0", ChangeProblem.None, "0")]
    [InlineData("7", "0", ChangeProblem.UnknownCurrentValue, "")]
    [InlineData("2", "5", ChangeProblem.ValueNotAllowed, "")]
    [InlineData("2", "2", ChangeProblem.AlreadySet, "")]
    [InlineData("Custom", "0", ChangeProblem.UnknownCurrentValue, "")]
    public void OnlyTheListedValuesAreAllowed(string current, string requested, ChangeProblem problem, string written)
    {
        var check = ChangeRules.Check(Entry(values: new[] { "0", "1", "2" }), current, requested);
        Assert.Equal((problem, written), (check.Problem, check.NewRaw));
    }

    [Theory]
    [InlineData("100.000000", "75", ChangeProblem.None, "75.000000")]
    [InlineData("100", "75", ChangeProblem.None, "75")]
    [InlineData("100", "75.5", ChangeProblem.ValueNotAllowed, "")]
    [InlineData("100.0", "75.25", ChangeProblem.None, "75.25")]
    [InlineData("100", "40", ChangeProblem.ValueNotAllowed, "")]
    [InlineData("100", "101", ChangeProblem.ValueNotAllowed, "")]
    [InlineData("100", "NaN", ChangeProblem.ValueNotAllowed, "")]
    [InlineData("100", "7e1", ChangeProblem.ValueNotAllowed, "")]
    [InlineData("100.000000", "100", ChangeProblem.AlreadySet, "")]
    [InlineData("1.0f", "75", ChangeProblem.UnknownCurrentValue, "")]
    public void ANumberStaysInItsRangeAndStyle(string current, string requested, ChangeProblem problem, string written)
    {
        var check = ChangeRules.Check(Entry(50, 100), current, requested);
        Assert.Equal((problem, written), (check.Problem, check.NewRaw));
    }

    [Fact]
    public void AnEntryWithNeitherListNorRangeAllowsNothing() =>
        Assert.Equal(ChangeProblem.UnknownSetting, ChangeRules.Check(Entry(), "1", "0").Problem);

    [Fact]
    public void AStoredChangeReadsBackAndAnythingElseReadsAsNothing()
    {
        var proposal = new ChangeProposal(new string('a', 32), DateTime.UtcNow, "steam:1", "{Documents}/x.ini", new string('b', 32), "A", "K", "1", "0");
        var record = new ChangeRecord(proposal, ChangeState.Pending, "Game", "Thing");
        var json = ChangeJson.Write(record);
        Assert.Equal(record, ChangeJson.Read(json));

        string[] bad =
        {
            "", "null", "[]", "42", "{}", "{\"Proposal\":null}", "{\"Proposal\":{}}", json[..(json.Length / 2)], new string('[', 5000),
            json.Replace(new string('a', 32), "..\\\\..\\\\evil"), json.Replace("\"Pending\"", "99"), json.Replace("\"Pending\"", "\"Nonsense\""),
            json.Replace("\"NewValue\": \"0\"", "\"NewValue\": \"0\\nX=1\""), json.Replace("\"Key\": \"K\"", "\"Key\": null"),
            json.Replace("\"GameId\": \"steam:1\"", "\"GameId\": {}"), json.Replace("\"NewValue\": \"0\"", "\"NewValue\": null"),
        };
        foreach (var text in bad) Assert.Null(ChangeJson.Read(text));
    }
}

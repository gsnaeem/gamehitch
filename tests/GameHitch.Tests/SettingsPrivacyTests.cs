using System.Text;
using GameHitch.Core.Settings;

namespace GameHitch.Tests;

/// <summary>Attacks on the allow-list. Every secret here is invented.</summary>
public class SettingsPrivacyTests
{
    private static readonly PrivacyFilter Filter = new(new[] { "Zebediah", "ZEB-DESKTOP" });
    private static bool Allows(string key, string value, string section = "", bool graphicsOnly = false) =>
        Filter.Allows(new SettingEntry(section, key, value), graphicsOnly);

    [Theory]
    // keys that name something private, even with a graphics word in them and a harmless value
    [InlineData("PlayerName")]
    [InlineData("name")]
    [InlineData("PLAYERNAME")]
    [InlineData("lastusedusername")]
    [InlineData("UserId")]
    [InlineData("playerid")]
    [InlineData("LastLoggedInAccountId")]
    [InlineData("AuthToken")]
    [InlineData("SessionKey")]
    [InlineData("EmailAddress")]
    [InlineData("ServerIP")]
    [InlineData("LastServerAddress")]
    [InlineData("hdr_screenshot_directory")]
    [InlineData("ShaderCachePath")]
    [InlineData("OutputDeviceName")]
    [InlineData("MachineGUID")]
    [InlineData("HardwareSerial")]
    [InlineData("VoiceChatQuality")]
    [InlineData("MicrophoneQuality")]
    [InlineData("SoundQuality")]
    [InlineData("MouseSmoothing")]
    [InlineData("KeyBindingToggleShadows")]
    [InlineData("GstKeyBinding.Render")]
    [InlineData("GstInput.MouseSmoothing")]
    [InlineData("GstAudio.Quality")]
    [InlineData("ClanTagEffect")]
    [InlineData("ShadowQuality_76561198000000000")]
    [InlineData("ShadowQuality_deadbeef0123456789")]
    [InlineData("Quality_Zebediah")]
    public void PrivateKeysAreDenied(string key)
    {
        Assert.False(Allows(key, "1"), key);
        Assert.False(Allows(key, "1", "Rendering"), key);
        Assert.False(Allows(key, "1", graphicsOnly: true), key);
    }

    [Theory]
    // private values hiding under perfectly ordinary graphics keys
    [InlineData("hunter2")]
    [InlineData("DarkSlayer")]
    [InlineData("Ultra Zebediah")]
    [InlineData("zeb-desktop")]
    [InlineData("someone@example.com")]
    [InlineData("C:\\Users\\someone\\Pictures")]
    [InlineData("C:/Users/someone")]
    [InlineData("\\\\nas\\share")]
    [InlineData("https://example.com/x")]
    [InlineData("192.168.0.17")]
    [InlineData("192.168.0.17:27015")]
    [InlineData("AA:BB:CC:DD:EE:FF")]
    [InlineData("3f2504e0-4f89-11d3-9a0c-0305e82c3301")]
    [InlineData("{3F2504E0-4F89-11D3-9A0C-0305E82C3301}")]
    [InlineData("76561198000000000")]
    [InlineData("1234567")]
    [InlineData("9a8b7c6d5e4f9a8b7c6d5e4f9a8b7c6d")]
    [InlineData("dGhpcyBpcyBhIHNlY3JldCB0b2tlbg==")]
    [InlineData("eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.abc")]
    [InlineData("(Name=\"Bob\",X=1)")]
    [InlineData("2024-03-05")]
    public void PrivateValuesAreDeniedUnderGraphicsKeys(string value)
    {
        Assert.False(Allows("ShadowQuality", value), value);
        Assert.False(Allows("TextureStreamingQuality", value), value);
    }

    [Theory]
    [InlineData("CharacterSettings_DarkSlayer")]
    [InlineData("Profile.76561198000000000")]
    [InlineData("Zebediah")]
    [InlineData("ChatSettings")]
    [InlineData("Voice")]
    [InlineData("/Script/Game.ChatSettings")]
    [InlineData("Servers.example.com")]
    public void UnknownOrPrivateSectionsDropEverythingInThem(string section) => Assert.False(Allows("ShadowQuality", "2", section));

    [Theory]
    [InlineData("sg.ShadowQuality", "2", "ScalabilityGroups")]
    [InlineData("ResolutionSizeX", "2560", "/Script/FortniteGame.FortGameUserSettings")]
    [InlineData("bEnableDLSSFrameGeneration", "True", "/Script/Engine.GameUserSettings")]
    [InlineData("LowInputLatencyModeIsEnabled", "True", "")]
    [InlineData("r.PathTracing", "1", "")]
    [InlineData("GstRender.VolumetricQuality", "3", "")]
    [InlineData("AntiAliasingMethod", "EAntiAliasingMethod::TSR", "")]
    [InlineData("WindowMode", "Borderless", "")]
    [InlineData("Resolution", "2560x1440", "")]
    [InlineData("setting.stream_memory", "3145728", "VideoConfig")]
    [InlineData("DlssMode", "Quality", "/Game/Blueprints/RayTracingSettings.RayTracingSettings_C")]
    public void OrdinaryGraphicsSettingsPass(string key, string value, string section) => Assert.True(Allows(key, value, section));

    [Fact]
    public void ASecretLadenFileLeavesNoTraceInTheSnapshot()
    {
        var text = """
            [/Script/Engine.GameUserSettings]
            ResolutionSizeX=1920
            PlayerName=SECRETNICK
            LastUserName=SECRETNICK
            AccountToken=SECRETTOKEN
            ShadowQuality=SECRETNICK
            Email=secret@example.com
            [Account_SECRETSECTION]
            ShadowQuality=1
            [ChatSettings]
            TextureQuality=SECRETCHAT
            [Rendering]
            OutputDeviceName=SECRETHEADSET
            Quality=C:\Users\SECRETUSER\x
            SECRETKEY_ffffffffffff0000=1
            """;
        var file = SnapshotBuilder.Build("{LocalAppData}/x.ini", "unreal", SettingsFormat.Ini, Encoding.UTF8.GetBytes(text), DateTime.UnixEpoch, Filter);
        var json = SnapshotBuilder.ToJson(new GameSettingsSnapshot { GameId = "test:1", Files = { file } });

        Assert.DoesNotContain("SECRET", json, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("ResolutionSizeX", Assert.Single(file.Entries).Key);
        Assert.True(file.Dropped >= 8);
    }

    [Fact]
    public void ParserFailuresCarryNoText()
    {
        var p = SettingsParsers.Parse(Encoding.UTF8.GetBytes("{\"token\":\"SECRET\" oops"), SettingsFormat.Json);
        Assert.Equal(SettingsFileStatus.UnknownFormat, p.Status);
        Assert.Empty(p.Entries);
    }
}

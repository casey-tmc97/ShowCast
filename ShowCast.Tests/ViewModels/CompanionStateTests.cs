using System.Text.Json;
using ShowCast.ViewModels;
using Xunit;

namespace ShowCast.Tests.ViewModels;

public class CompanionStateTests
{
    [Fact]
    public void BuildCompanionState_AudioSection_IncludesPlaylistsArray()
    {
        var vm = new MainViewModel();
        var json = vm.BuildCompanionState();
        var doc = JsonDocument.Parse(json);
        var audio = doc.RootElement.GetProperty("audio");
        var playlists = audio.GetProperty("playlists");
        Assert.Equal(JsonValueKind.Array, playlists.ValueKind);
    }

    [Fact]
    public void BuildCompanionState_AudioSection_PlaylistsHaveIdAndName()
    {
        var vm = new MainViewModel();
        // Clear existing playlists and add a known test playlist
        vm.AudioChannels[0].Player.Playlists.Clear();
        vm.AudioChannels[0].Player.CreatePlaylist("Test Playlist");

        var json = vm.BuildCompanionState();
        var doc = JsonDocument.Parse(json);
        var playlists = doc.RootElement.GetProperty("audio").GetProperty("playlists");

        // Verify we have at least one playlist
        Assert.Equal(1, playlists.GetArrayLength());

        var first = playlists[0];
        Assert.Equal(JsonValueKind.String, first.GetProperty("id").ValueKind);
        Assert.Equal(JsonValueKind.String, first.GetProperty("name").ValueKind);
        Assert.Equal("Test Playlist", first.GetProperty("name").GetString());
    }

    [Fact]
    public void BuildCompanionState_AudioSection_EmptyPlaylistsWhenNone()
    {
        var vm = new MainViewModel();
        // Clear all playlists from all audio channels
        foreach (var channel in vm.AudioChannels)
        {
            channel.Player.Playlists.Clear();
        }

        var json = vm.BuildCompanionState();
        var doc = JsonDocument.Parse(json);
        var playlists = doc.RootElement.GetProperty("audio").GetProperty("playlists");

        // Verify the playlists array is empty
        Assert.Equal(JsonValueKind.Array, playlists.ValueKind);
        Assert.Equal(0, playlists.GetArrayLength());
    }

    [Fact]
    public void BuildCompanionState_PlaylistId_MatchesActualPlaylistGuid()
    {
        var vm = new MainViewModel();
        var expectedId = vm.AudioChannels[0].Player.Playlists[0].Id.ToString();
        var json = vm.BuildCompanionState();
        var doc = JsonDocument.Parse(json);
        var playlists = doc.RootElement.GetProperty("audio").GetProperty("playlists");
        var ids = playlists.EnumerateArray().Select(p => p.GetProperty("id").GetString()).ToList();
        Assert.Contains(expectedId, ids);
    }

    [Fact]
    public void BuildCompanionState_PageTimer_InactiveWhenNothingLive()
    {
        var vm = new MainViewModel();
        var json = vm.BuildCompanionState();
        var doc = JsonDocument.Parse(json);
        var pageTimer = doc.RootElement.GetProperty("pageTimer");

        Assert.False(pageTimer.GetProperty("active").GetBoolean());
        Assert.Equal(0, pageTimer.GetProperty("remainingMs").GetInt64());
        Assert.Equal(0, pageTimer.GetProperty("durationMs").GetInt64());
    }

    [Fact]
    public void BuildCompanionState_Recording_IdleWhenNotRecording()
    {
        var vm = new MainViewModel();
        using var doc = System.Text.Json.JsonDocument.Parse(vm.BuildCompanionState());
        var rec = doc.RootElement.GetProperty("recording");

        Assert.False(rec.GetProperty("active").GetBoolean());
        Assert.Equal(0, rec.GetProperty("elapsedMs").GetInt64());
        Assert.Equal("", rec.GetProperty("fileName").GetString());
        Assert.Equal(System.Text.Json.JsonValueKind.String, rec.GetProperty("message").ValueKind);
    }

    [Fact]
    public void BuildCompanionState_Ltc_UnlockedWithoutSource()
    {
        var vm = new MainViewModel();
        using var doc = System.Text.Json.JsonDocument.Parse(vm.BuildCompanionState());
        var ltc = doc.RootElement.GetProperty("ltc");

        Assert.False(ltc.GetProperty("locked").GetBoolean());
        Assert.Equal("", ltc.GetProperty("timecode").GetString());
    }

    [Fact]
    public void BuildCompanionState_Ltc_LockedShowsTimecode()
    {
        var vm = new MainViewModel();
        // Feed 2 s of generated LTC straight into the reader, as a source would.
        var enc = new ShowCast.Core.LtcEncoder();
        var start = new ShowCast.Core.Timecode(10, 0, 0, 0, true);
        var buf = new float[1602];
        for (int k = 0; k < 60; k++)
        {
            int n = k % 5 == 4 ? 1601 : 1602;   // 48000·1001/30000 ≈ 1601.6
            enc.WriteFrame(start.AddFrames(k, 29.97), buf.AsSpan(0, n));
            vm.Ltc.OnSamples(buf.AsSpan(0, n), 48000);
        }

        using var doc = System.Text.Json.JsonDocument.Parse(vm.BuildCompanionState());
        var ltc = doc.RootElement.GetProperty("ltc");
        Assert.True(ltc.GetProperty("locked").GetBoolean());
        Assert.StartsWith("10:00:0", ltc.GetProperty("timecode").GetString());
        Assert.Contains(";", ltc.GetProperty("timecode").GetString());
    }
}

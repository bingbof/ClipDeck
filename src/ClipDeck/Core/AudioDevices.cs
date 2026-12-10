using System;
using System.Collections.Generic;
using NAudio.CoreAudioApi;

namespace ClipDeck.Core;

public sealed record AudioDeviceInfo(string Id, string Name, bool IsDefault)
{
    /// <summary>Sentinel Id meaning "follow the Windows default device".</summary>
    public const string DefaultId = "__default__";

    // shown in the device pickers, which are lowercase like the rest of the UI
    public override string ToString() => (IsDefault ? $"{Name}  (default)" : Name).ToLowerInvariant();
}

public static class AudioDevices
{
    public static List<AudioDeviceInfo> Inputs() => Enumerate(DataFlow.Capture);
    public static List<AudioDeviceInfo> Outputs() => Enumerate(DataFlow.Render);

    private static List<AudioDeviceInfo> Enumerate(DataFlow flow)
    {
        var list = new List<AudioDeviceInfo>
        {
            new(AudioDeviceInfo.DefaultId,
                flow == DataFlow.Capture ? "Default microphone" : "Default playback device",
                false),
        };

        try
        {
            using var en = new MMDeviceEnumerator();
            string? defaultId = null;
            try
            {
                using var def = en.GetDefaultAudioEndpoint(flow, Role.Multimedia);
                defaultId = def.ID;
            }
            catch { /* no endpoint of this kind present */ }

            using var devices = en.EnumerateAudioEndPoints(flow, DeviceState.Active);
            foreach (var d in devices)
            {
                try { list.Add(new AudioDeviceInfo(d.ID, d.FriendlyName, d.ID == defaultId)); }
                catch (Exception ex) { Log.Warn($"Skipping an audio endpoint: {ex.Message}"); }
            }
        }
        catch (Exception ex)
        {
            Log.Error("Audio device enumeration failed", ex);
        }

        return list;
    }

    /// <summary>
    /// A resolved endpoint, and whether it is the one that was actually asked for.
    /// </summary>
    public sealed record ResolvedDevice(MMDevice Device, bool IsSubstitute);

    /// <summary>
    /// Resolves a stored device Id to a live endpoint, falling back to the Windows default
    /// if it has gone away since settings were written.
    ///
    /// The fallback keeps audio flowing, but it is reported rather than hidden: an audio
    /// interface that is switched off would otherwise look exactly like a working one in
    /// the UI, right up until the clip is played back.
    /// </summary>
    /// <summary>Whether a specific endpoint exists and is active right now. Logs nothing.</summary>
    public static bool IsActive(string id)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            using var d = en.GetDevice(id);
            return d.State == DeviceState.Active;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>The Id of the current default endpoint for a direction, or null.</summary>
    public static string? DefaultId(DataFlow flow)
    {
        try
        {
            using var en = new MMDeviceEnumerator();
            using var d = en.GetDefaultAudioEndpoint(flow, Role.Multimedia);
            return d.ID;
        }
        catch
        {
            return null;
        }
    }

    public static ResolvedDevice? Resolve(string? id, DataFlow flow)
    {
        var en = new MMDeviceEnumerator();
        try
        {
            bool wantedSpecific = !string.IsNullOrWhiteSpace(id) && id != AudioDeviceInfo.DefaultId;

            if (wantedSpecific)
            {
                // GetDevice succeeds for an unplugged or disabled endpoint too, and capture
                // then fails to start on it — so an unplugged interface never reached the
                // fallback and the tap simply went silent. Only an active device counts.
                try
                {
                    var d = en.GetDevice(id!);
                    if (d.State == DeviceState.Active) return new ResolvedDevice(d, IsSubstitute: false);
                    Log.Warn($"Audio device \"{d.FriendlyName}\" is {d.State}; falling back to the Windows default.");
                    d.Dispose();
                }
                catch (Exception ex)
                {
                    Log.Warn($"Audio device {id} is unavailable ({ex.Message}); " +
                             "falling back to the Windows default.");
                }
            }

            return new ResolvedDevice(en.GetDefaultAudioEndpoint(flow, Role.Multimedia),
                                      IsSubstitute: wantedSpecific);
        }
        catch (Exception ex)
        {
            Log.Error($"No usable {flow} audio endpoint", ex);
            return null;
        }
        finally
        {
            en.Dispose();
        }
    }
}

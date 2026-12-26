using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace Meridian.EarthquakeWarning.Services;

public sealed record AudioCue(string FileName, double StartSeconds, double DelaySeconds = 0);

public sealed record AudioOutputDevice(string Id, string Name)
{
    public override string ToString() => Name;
}

public sealed class AudioService
{
    private const string DefaultDeviceName = "默认设备";

    private readonly string _audioDirectory;
    private readonly object _gate = new();

    private CancellationTokenSource? _currentCts;
    private IWavePlayer? _currentOutput;
    private Task _playbackTask = Task.CompletedTask;
    private readonly List<CancellationTokenSource> _overlayCts = [];
    private readonly List<IWavePlayer> _overlayOutputs = [];
    private float? _originalMasterVolume;
    private string? _originalVolumeDeviceId;
    private DateTime _lastVolumeRestoreDeadline = DateTime.MinValue;
    private volatile bool _playing;

    public bool IsPlaying => _playing;

    public AudioService()
    {
        var pluginDirectory = Path.GetDirectoryName(typeof(AudioService).Assembly.Location)
            ?? AppContext.BaseDirectory;

        _audioDirectory = Path.Combine(pluginDirectory, "Assets", "Audio");
    }

    /// <summary>
    /// 枚举当前活动的音频输出设备，返回完整的设备名称（使用 Core Audio 的 FriendlyName，而非会被截断的 WinMM 设备名）。
    /// </summary>
    public IReadOnlyList<AudioOutputDevice> GetOutputDevices()
    {
        var devices = new List<AudioOutputDevice>();

        try
        {
            using var enumerator = new MMDeviceEnumerator();

            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    var id = device.ID;
                    var name = device.FriendlyName;

                    if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                        devices.Add(new AudioOutputDevice(id, name));
                }
                catch { }
                finally
                {
                    try { device.Dispose(); }
                    catch { }
                }
            }
        }
        catch { }

        return devices;
    }

    public static string GetDefaultDeviceDisplayName() => DefaultDeviceName;

    private MMDevice? TryResolveOutputDevice(string? deviceId)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();

            if (!string.IsNullOrWhiteSpace(deviceId))
            {
                foreach (var candidate in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
                {
                    if (string.Equals(candidate.ID, deviceId, StringComparison.OrdinalIgnoreCase))
                        return candidate;

                    candidate.Dispose();
                }
            }

            return enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
        }
        catch
        {
            return null;
        }
    }

    private IWavePlayer InitOutput(IWaveProvider provider)
    {
        var device = TryResolveOutputDevice(Plugin.Current?.Settings.AudioOutputDeviceId);

        if (device is not null)
        {
            WasapiOut? wasapiOut = null;

            try
            {
                wasapiOut = new WasapiOut(device, AudioClientShareMode.Shared, true, 200);
                wasapiOut.Init(provider);
                return wasapiOut;
            }
            catch
            {
                try { wasapiOut?.Dispose(); }
                catch { }
            }
        }

        var waveOut = new WaveOutEvent();
        waveOut.Init(provider);
        return waveOut;
    }

    private string GetAudioPath(string fileName)
    {
        var path = Path.Combine(_audioDirectory, fileName);
        if (!File.Exists(path))
            throw new FileNotFoundException("Audio file not found.", path);
        if (new FileInfo(path).Length <= 44)
            throw new InvalidDataException("Audio file is empty or invalid.");
        return path;
    }

    public double GetDurationSeconds(string fileName)
    {
        using var reader = new AudioFileReader(GetAudioPath(fileName));
        return reader.TotalTime.TotalSeconds;
    }

    public void PlaySequence(IReadOnlyList<AudioCue> cues, CancellationToken cancellationToken)
    {
        if (cues.Count == 0)
            return;

        lock (_gate)
        {
            var previous = _playbackTask;
            _currentCts?.Cancel();

            var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

            _currentCts = cts;
            _playing = true;
            _playbackTask = RunSequenceAsync(previous, cues, cts);
        }
    }

    private async Task RunSequenceAsync(Task previous, IReadOnlyList<AudioCue> cues, CancellationTokenSource cts)
    {
        try { await previous.ConfigureAwait(false); }
        catch { }

        try
        {
            foreach (var cue in cues)
            {
                cts.Token.ThrowIfCancellationRequested();

                if (cue.DelaySeconds > 0)
                    await Task.Delay((int)(cue.DelaySeconds * 1000), cts.Token).ConfigureAwait(false);

                await PlayFileAsync(cue, cts.Token, false).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ErrorReporter.Report(ex, "AudioService.RunSequence", true); }
        finally
        {
            lock (_gate)
            {
                if (ReferenceEquals(_currentCts, cts))
                {
                    _currentCts = null;
                    _currentOutput = null;
                    _playing = false;
                }
            }
        }
    }

    private async Task PlayFileAsync(AudioCue cue, CancellationToken token, bool overlay)
    {
        using var reader = new AudioFileReader(GetAudioPath(cue.FileName));

        var maxStart = Math.Max(0, reader.TotalTime.TotalSeconds - 0.05);
        var start = Math.Clamp(cue.StartSeconds, 0, maxStart);

        if (start > 0)
            reader.CurrentTime = TimeSpan.FromSeconds(start);

        using var output = InitOutput(reader);

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        output.PlaybackStopped += (_, _) => completion.TrySetResult();

        using var registration = token.Register(() =>
        {
            try { output.Stop(); }
            catch { }
        });

        lock (_gate)
        {
            if (overlay)
                _overlayOutputs.Add(output);
            else
                _currentOutput = output;
        }

        output.Play();

        try
        {
            await completion.Task.ConfigureAwait(false);
            token.ThrowIfCancellationRequested();
        }
        finally
        {
            lock (_gate)
            {
                if (overlay)
                    _overlayOutputs.Remove(output);
                else if (ReferenceEquals(_currentOutput, output))
                    _currentOutput = null;
            }
        }
    }

    public void PlayOverlay(string fileName, CancellationToken cancellationToken)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        lock (_gate)
            _overlayCts.Add(cts);

        _ = RunOverlayAsync(new AudioCue(fileName, 0), cts);
    }

    private async Task RunOverlayAsync(AudioCue cue, CancellationTokenSource cts)
    {
        try { await PlayFileAsync(cue, cts.Token, true).ConfigureAwait(false); }
        catch (OperationCanceledException) { }
        catch (Exception ex) { ErrorReporter.Report(ex, "AudioService.RunOverlay", true); }
        finally
        {
            lock (_gate)
                _overlayCts.Remove(cts);
        }
    }

    public void StopAll()
    {
        CancellationTokenSource? cts;
        IWavePlayer? output;
        CancellationTokenSource[] overlays;
        IWavePlayer[] overlayOutputs;

        lock (_gate)
        {
            cts = _currentCts;
            output = _currentOutput;
            overlays = [.. _overlayCts];
            overlayOutputs = [.. _overlayOutputs];
            _playing = false;
        }

        try { output?.Stop(); }
        catch { }

        foreach (var overlayOutput in overlayOutputs)
        {
            try { overlayOutput.Stop(); }
            catch { }
        }

        try { cts?.Cancel(); }
        catch { }

        foreach (var overlay in overlays)
        {
            try { overlay.Cancel(); }
            catch { }
        }
    }

    public void ForceMasterVolume(int level)
    {
        try
        {
            using var endpoint = TryResolveOutputDevice(Plugin.Current?.Settings.AudioOutputDeviceId);
            if (endpoint is null) return;

            _originalMasterVolume ??= endpoint.AudioEndpointVolume.MasterVolumeLevelScalar;
            _originalVolumeDeviceId ??= endpoint.ID;

            endpoint.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(level, 0, 100) / 100f;
            _lastVolumeRestoreDeadline = DateTime.UtcNow.AddSeconds(10);
        }
        catch (Exception ex) { ErrorReporter.Report(ex, "AudioService.ForceMasterVolume", true); }
    }

    public void RestoreMasterVolume()
    {
        var originalLevel = _originalMasterVolume;
        var originalDeviceId = _originalVolumeDeviceId;

        _originalMasterVolume = null;
        _originalVolumeDeviceId = null;

        if (originalLevel is null)
            return;

        try
        {
            using var endpoint = TryResolveOutputDevice(originalDeviceId);
            if (endpoint is null) return;

            endpoint.AudioEndpointVolume.MasterVolumeLevelScalar = originalLevel.Value;
        }
        catch (Exception ex) { ErrorReporter.Report(ex, "AudioService.RestoreMasterVolume", true); }
    }

    public void ScheduleRestoreAfter10Seconds()
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        _lastVolumeRestoreDeadline = deadline;

        _ = Task.Run(async () =>
        {
            var wait = deadline - DateTime.UtcNow;

            if (wait > TimeSpan.Zero)
                await Task.Delay(wait);

            if (_lastVolumeRestoreDeadline == deadline)
                RestoreMasterVolume();
        });
    }
}
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace Bragi.Client.Audio;

/// <summary>Which Windows devices the link uses; null means that direction is off.
/// SendCommsSeparately: Discord goes as a stream of its own (bragi#93).</summary>
public sealed record AudioDevices(string? Playback, string? Capture, bool CaptureIsLoopback, bool SendCommsSeparately = false)
{
    public static readonly AudioDevices Off = new(null, null, false);

    public static string FilePath => Path.Combine(Config.RocLinkConfig.ConfigDir, "audio.json");

    public static AudioDevices Load()
    {
        try
        {
            return JsonSerializer.Deserialize<AudioDevices>(File.ReadAllText(FilePath)) ?? Off;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            return Off;
        }
    }

    public void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
        File.WriteAllText(FilePath, JsonSerializer.Serialize(this));
    }
}

/// <summary>A Windows audio endpoint, for the menu.</summary>
public sealed record AudioEndpoint(string Id, string Name);

/// <summary>What the link is doing right now, for the menu (Tray/AudioMenu.cs).</summary>
public sealed record LinkReport(
    AudioDevices Devices,
    string? PlaybackName,
    string? CaptureName,
    bool Receiving,
    float ReceiveLevel,
    float SendLevel,
    float SourceLevel,
    string? Problem,
    CommsReport? Comms = null);

/// <summary>The Discord stream (bragi#93): whether Discord runs, its level,
/// the devices it plays on, and why capturing failed if it did.</summary>
public sealed record CommsReport(bool Running, float Level, IReadOnlyList<AudioEndpoint> PlayingOn, string? Problem);

/// <summary>
/// The Windows tray app's own audio link to the Bragi host, instead of
/// Voicemeeter's VBAN: it plays the host's headset mic (VBAN stream
/// VbanStreamSend, from the host) on a chosen output device, and sends a
/// chosen input device, or what an output device is playing (loopback), as
/// VbanStreamReceive to the host. 48 kHz, 16-bit stereo, as the host's
/// PipeWire modules expect. Voicemeeter's own VBAN must be off: both would
/// want UDP port 6980.
///
/// Devices go away and come back (unplugged, or reopened when Voicemeeter
/// changes a bus from WDM to MME), so a health check every half second
/// restarts the link when a device stops, and when the captured device is
/// playing sound but none of it reaches us. A capture can also go silent
/// without stopping, as it did after a Remote Desktop session, so the link
/// also restarts when the login session moves or a device it uses comes
/// back (LinkWatch). Why it restarted goes to audio.log (AudioLog).
///
/// Only the menu and the health check may take _lock. A restart holds it
/// while it calls into Windows, so NAudio's threads and Windows' device
/// notifications leave a note in _events instead, which the next health check
/// reads. When they waited for the lock themselves, a Remote Desktop session
/// could leave both sides waiting for good.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class VbanLink : IDisposable
{
    private const int Rate = 48000, Channels = 2;
    private static readonly TimeSpan Tick = TimeSpan.FromMilliseconds(500);

    // Changed live by SetHost (LAN fallback, bragi#81): the send loop's
    // target and the receive loop's sender filter.
    private volatile IPAddress _host;
    private readonly int _port;
    private readonly string _receiveStream; // what the host sends us
    private readonly string _sendStream;    // what we send the host
    internal readonly object _lock = new();
    private readonly ConcurrentQueue<Action> _events = new(); // run under _lock by the health check
    private readonly Timer _health;
    private readonly string? _aliveFile;
    private DateTime _nextAlive = DateTime.MinValue;
    private int _checking;
    private long _checkStarted;
    private bool _hangLogged;
    private Session? _session;
    private MMDevice? _meterDevice;
    private string? _meterId;
    private DateTime _retryAt = DateTime.MaxValue;
    private readonly LinkWatch _watch = new();
    private readonly MMDeviceEnumerator? _deviceEvents;
    private readonly DeviceNotifications? _deviceNotifications;
    private float _receiveLevel, _sendLevel, _sourceLevel, _commsLevel;
    private AppCapture? _comms;
    private bool _disposed;

    /// <summary>The audio groups sent as streams of their own, group -> VBAN
    /// stream name, for the hub (audio_groups, bragi#93).</summary>
    public IReadOnlyDictionary<string, string> GroupStreams => _comms is { } c
        ? new Dictionary<string, string> { ["comms"] = c.Stream }
        : new Dictionary<string, string>();

    /// <summary>Raised when GroupStreams changed.</summary>
    public event Action? GroupsChanged;

    /// <summary>The Discord stream's name: the main one's (cut to fit VBAN's 16 bytes) and "Comms".</summary>
    public static string CommsStreamName(string sendStream) =>
        (sendStream.Length > 11 ? sendStream[..11] : sendStream) + "Comms";

    public string? Problem { get; private set; }
    public AudioDevices Devices { get; private set; } = AudioDevices.Off;
    public string? PlaybackName { get; private set; }
    public string? CaptureName { get; private set; }

    /// <summary>Raised from any thread when the report may have changed.</summary>
    public event Action? Changed;

    public VbanLink(string host, int port, string receiveStream, string sendStream, string? aliveFile = null)
    {
        _host = IPAddress.Parse(host);
        _port = port;
        _receiveStream = receiveStream;
        _sendStream = sendStream;
        _aliveFile = aliveFile;
        try
        {
            _deviceEvents = new MMDeviceEnumerator();
            _deviceNotifications = new DeviceNotifications(this);
            _deviceEvents.RegisterEndpointNotificationCallback(_deviceNotifications);
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or InvalidCastException)
        {
            _deviceEvents?.Dispose();
            _deviceEvents = null;
            _deviceNotifications = null; // the health check still catches most of it
        }
        _health = new Timer(_ => HealthCheck(), null, Tick, Tick);
    }

    /// <summary>Sends to, and accepts audio from, this address from now on.</summary>
    public void SetHost(string host) => _host = IPAddress.Parse(host);

    public bool Receiving => _session is { } s && DateTime.UtcNow - s.LastReceived < TimeSpan.FromSeconds(2);

    public LinkReport Report => new(Devices, PlaybackName, CaptureName, Receiving,
        _receiveLevel, _sendLevel, _sourceLevel, Problem,
        _comms is { } c ? new CommsReport(c.ProcessId is not null, _commsLevel, c.PlayingOn, c.Problem) : null);

    public static IReadOnlyList<AudioEndpoint> Endpoints(DataFlow flow)
    {
        using var enumerator = new MMDeviceEnumerator();
        return enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active)
            .Select(d => new AudioEndpoint(d.ID, d.FriendlyName)).OrderBy(e => e.Name).ToList();
    }

    /// <summary>Starts (or restarts) with these devices.</summary>
    public void Apply(AudioDevices devices)
    {
        var groupsChanged = false;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            StopSession();
            groupsChanged = SyncComms(devices.SendCommsSeparately);
            Devices = devices;
            Problem = null;
            _retryAt = DateTime.MaxValue;
            PlaybackName = devices.Playback is { } p ? NameOf(p) : null;
            CaptureName = devices.Capture is { } c ? NameOf(c) : null;
            if (devices.Playback is null && devices.Capture is null)
            {
                Changed?.Invoke();
                if (groupsChanged)
                {
                    GroupsChanged?.Invoke();
                }
                return;
            }
            var session = new Session(this);
            try
            {
                session.Start(devices);
                _session = session;
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AddressAlreadyInUse)
            {
                session.Stop();
                Problem = $"UDP port {_port} is in use. Turn Voicemeeter's VBAN off (Menu > VBAN); this retries by itself.";
                AudioLog.Write(Problem);
                _retryAt = DateTime.UtcNow.AddSeconds(10);
            }
            catch (Exception ex) when (ex is SocketException or System.Runtime.InteropServices.COMException or InvalidOperationException or ArgumentException)
            {
                session.Stop();
                Problem = $"Audio didn't start ({ex.Message.Trim()}); trying again.";
                AudioLog.Write(Problem);
                _retryAt = DateTime.UtcNow.AddSeconds(5);
            }
        }
        Changed?.Invoke();
        if (groupsChanged)
        {
            GroupsChanged?.Invoke();
        }
    }

    /// <summary>Starts or stops the Discord stream. True when that changed.
    /// Kept across restarts of the main link: it has its own socket.</summary>
    private bool SyncComms(bool wanted)
    {
        if (wanted == (_comms is not null))
        {
            return false;
        }
        if (wanted)
        {
            _comms = new AppCapture("Discord", CommsStreamName(_sendStream), 1, () => _host, _port);
        }
        else
        {
            _comms!.Dispose();
            _comms = null;
            _commsLevel = 0;
        }
        return true;
    }

    private static string? NameOf(string id)
    {
        try
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.GetDevice(id).FriendlyName;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException)
        {
            return null; // not plugged in right now
        }
    }

    /// <summary>A device stopped under us (from NAudio's threads): start over shortly. Must not block.</summary>
    internal void SessionFailed(Session session, string what) => _events.Enqueue(() =>
    {
        if (_session != session)
        {
            return; // already replaced or stopped on purpose
        }
        StopSession();
        Problem = $"{what} stopped; restarting.";
        AudioLog.Write(Problem);
        _retryAt = DateTime.UtcNow.AddSeconds(2);
    });

    /// <summary>From Windows' device notifications: one of our devices is usable again. Must not block.</summary>
    internal void DeviceBecameActive(string id) => _events.Enqueue(() =>
    {
        if (string.Equals(id, Devices.Capture, StringComparison.OrdinalIgnoreCase))
        {
            _watch.DeviceReturned(CaptureName ?? "the captured device", DateTime.UtcNow);
        }
        else if (string.Equals(id, Devices.Playback, StringComparison.OrdinalIgnoreCase))
        {
            _watch.DeviceReturned(PlaybackName ?? "the playback device", DateTime.UtcNow);
        }
    });

    /// <summary>Windows' audio device notifications. Called on Windows' threads; must not block.</summary>
    private sealed class DeviceNotifications(VbanLink link) : IMMNotificationClient
    {
        public void OnDeviceStateChanged(string deviceId, DeviceState newState)
        {
            if (newState == DeviceState.Active)
            {
                link.DeviceBecameActive(deviceId);
            }
        }

        public void OnDeviceAdded(string pwstrDeviceId) => link.DeviceBecameActive(pwstrDeviceId);

        public void OnDeviceRemoved(string deviceId)
        {
        }

        public void OnDefaultDeviceChanged(DataFlow flow, Role role, string defaultDeviceId)
        {
        }

        public void OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key)
        {
        }
    }

    /// <summary>The timer's tick. Skipped while the last one still runs, so a
    /// check stuck in Windows costs one thread and not one more every tick.</summary>
    internal void HealthCheck()
    {
        if (Interlocked.CompareExchange(ref _checking, 1, 0) != 0)
        {
            if (!_hangLogged && Environment.TickCount64 - Volatile.Read(ref _checkStarted) > 30_000)
            {
                _hangLogged = true;
                AudioLog.Write("The audio check has been stuck for 30 s; restart the app if there's no sound.");
            }
            return;
        }
        try
        {
            Volatile.Write(ref _checkStarted, Environment.TickCount64);
            Check();
            _hangLogged = false;
            if (_aliveFile is not null && DateTime.UtcNow >= _nextAlive)
            {
                _nextAlive = DateTime.UtcNow + AudioAlive.Every;
                AudioAlive.Write(_aliveFile, DateTime.Now);
            }
        }
        finally
        {
            Volatile.Write(ref _checking, 0);
        }
    }

    private void Check()
    {
        AudioDevices? restart = null;
        string? restartReason = null;
        bool changed;
        lock (_lock)
        {
            if (_disposed)
            {
                return;
            }
            var before = (Bars(_receiveLevel), Bars(_sendLevel), Bars(_sourceLevel), Receiving, Bars(_commsLevel),
                _comms?.ProcessId, _comms?.PlayingOn.Count, _comms?.Problem);
            var problemBefore = Problem;
            while (_events.TryDequeue(out var handle))
            {
                handle();
            }
            var session = _session;
            _receiveLevel = session?.TakeReceivePeak() ?? 0;
            _sendLevel = session?.TakeSendPeak() ?? 0;
            _sourceLevel = SourcePeak();
            _commsLevel = _comms?.TakePeak() ?? 0;

            // A Remote Desktop session taking the login session over (or
            // giving it back), a device coming back, or sound on the captured
            // device with nothing reaching us: start again (LinkWatch).
            var now = DateTime.UtcNow;
            if (WindowsSession.Current() is { } place)
            {
                _watch.SessionIs(place, now);
            }
            var verdict = _watch.Tick(now, session is not null && Devices.Capture is not null, _sourceLevel, _sendLevel);
            if (verdict.RestartReason is { } why)
            {
                restart = Devices;
                restartReason = why;
            }
            else if (verdict.Stuck && Problem is null)
            {
                Problem = $"Sound plays on {CaptureName ?? "the device"}, but none of it can be captured. Is something using it in exclusive mode?";
                AudioLog.Write(Problem);
            }
            else if (!verdict.Stuck && _sendLevel >= 0.0005f && Problem?.StartsWith("Sound plays on", StringComparison.Ordinal) == true)
            {
                Problem = null;
            }
            if (now >= _retryAt)
            {
                restart = Devices;
                restartReason ??= "retrying after: " + (Problem ?? "a failed start");
            }
            changed = Problem != problemBefore || before != (Bars(_receiveLevel), Bars(_sendLevel), Bars(_sourceLevel), Receiving, Bars(_commsLevel),
                _comms?.ProcessId, _comms?.PlayingOn.Count, _comms?.Problem);
        }
        if (restart is not null)
        {
            AudioLog.Write("Restarting the audio: " + restartReason);
            Apply(restart);
        }
        else if (changed)
        {
            Changed?.Invoke();
        }
    }

    /// <summary>The peak the captured device itself shows (what's playing on it), 0 when unknown.</summary>
    private float SourcePeak()
    {
        var id = Devices.Capture;
        try
        {
            if (id != _meterId)
            {
                _meterDevice?.Dispose();
                _meterDevice = null;
                _meterId = id;
                if (id is not null)
                {
                    using var enumerator = new MMDeviceEnumerator();
                    _meterDevice = enumerator.GetDevice(id);
                }
            }
            return _meterDevice?.AudioMeterInformation.MasterPeakValue ?? 0;
        }
        catch (Exception ex) when (ex is System.Runtime.InteropServices.COMException or ArgumentException or InvalidCastException)
        {
            _meterDevice?.Dispose();
            _meterDevice = null;
            _meterId = null; // look it up again next time
            return 0;
        }
    }

    private void StopSession()
    {
        _session?.Stop();
        _session = null;
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _disposed = true;
            if (_deviceEvents is not null && _deviceNotifications is not null)
            {
                try
                {
                    _deviceEvents.UnregisterEndpointNotificationCallback(_deviceNotifications);
                }
                catch (System.Runtime.InteropServices.COMException)
                {
                }
                _deviceEvents.Dispose();
            }
            StopSession();
            _comms?.Dispose();
            _comms = null;
            _meterDevice?.Dispose();
            _meterDevice = null;
        }
        _health.Dispose();
    }

    /// <summary>Level bars for a 0..1 peak: five steps over -60..0 dBFS.</summary>
    public static string Bars(float peak)
    {
        var filled = peak <= 0 ? 0 : (int)Math.Clamp(Math.Ceiling((20 * Math.Log10(peak) + 60) / 12), 0, 5);
        return new string('■', filled) + new string('□', 5 - filled);
    }

    /// <summary>
    /// One run of the link with one set of devices. Everything the audio
    /// threads touch lives here, so stopping a session can't pull state out
    /// from under a callback that's still finishing.
    /// </summary>
    internal sealed class Session
    {
        private readonly VbanLink _link;
        private readonly CancellationTokenSource _stop = new();
        private readonly List<float> _pending = new();
        private UdpClient? _udp;
        private WasapiOut? _output;
        private BufferedWaveProvider? _playBuffer;
        private IWaveIn? _capture;
        private BufferedWaveProvider? _captureBuffer;
        private ISampleProvider? _captureChain;
        private uint _counter;
        private float _receivePeak, _sendPeak;
        private volatile bool _stopping;

        public DateTime LastReceived { get; private set; } = DateTime.MinValue;

        public Session(VbanLink link) => _link = link;

        public float TakeReceivePeak() => Interlocked.Exchange(ref _receivePeak, 0);
        public float TakeSendPeak() => Interlocked.Exchange(ref _sendPeak, 0);

        public void Start(AudioDevices devices)
        {
            // Bound even when only sending: the host's packets would otherwise get ICMP replies.
            _udp = new UdpClient(new IPEndPoint(IPAddress.Any, _link._port));
            if (devices.Playback is not null)
            {
                StartPlayback(devices.Playback);
            }
            if (devices.Capture is not null)
            {
                StartCapture(devices.Capture, devices.CaptureIsLoopback);
            }
        }

        private static MMDevice Device(string id)
        {
            using var enumerator = new MMDeviceEnumerator();
            return enumerator.GetDevice(id);
        }

        private void StartPlayback(string id)
        {
            _playBuffer = new BufferedWaveProvider(new WaveFormat(Rate, 16, Channels))
            {
                BufferDuration = TimeSpan.FromMilliseconds(400),
                DiscardOnBufferOverflow = true,
                ReadFully = true, // silence while nothing arrives
            };
            _output = new WasapiOut(Device(id), AudioClientShareMode.Shared, true, 40);
            _output.Init(_playBuffer);
            _output.PlaybackStopped += (_, _) =>
            {
                if (!_stopping)
                {
                    _link.SessionFailed(this, "Playing the headset mic");
                }
            };
            _output.Play();
            var udp = _udp!;
            _ = Task.Run(() => ReceiveLoop(udp, _playBuffer, _stop.Token));
        }

        private async Task ReceiveLoop(UdpClient udp, BufferedWaveProvider buffer, CancellationToken token)
        {
            while (!token.IsCancellationRequested)
            {
                UdpReceiveResult result;
                try
                {
                    result = await udp.ReceiveAsync(token);
                }
                catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
                {
                    return;
                }
                catch (SocketException)
                {
                    continue; // e.g. an ICMP "port unreachable" from the host while it restarts
                }
                if (!result.RemoteEndPoint.Address.Equals(_link._host))
                {
                    continue;
                }
                var packet = Vban.Decode(result.Buffer);
                if (packet is null || packet.Stream != _link._receiveStream || packet.SampleRate != Rate || packet.Channels != Channels)
                {
                    continue;
                }
                var wasReceiving = DateTime.UtcNow - LastReceived < TimeSpan.FromSeconds(2);
                LastReceived = DateTime.UtcNow;
                var pcm = packet.Pcm.ToArray();
                Peak(ref _receivePeak, Pcm16Peak(pcm));
                // Keep latency low: if the buffer has run far ahead, start over from now.
                if (buffer.BufferedDuration > TimeSpan.FromMilliseconds(200))
                {
                    buffer.ClearBuffer();
                }
                buffer.AddSamples(pcm, 0, pcm.Length);
                if (!wasReceiving)
                {
                    _link.Changed?.Invoke();
                }
            }
        }

        private void StartCapture(string id, bool loopback)
        {
            var device = Device(id);
            _capture = loopback ? new WasapiLoopbackCapture(device) : new WasapiCapture(device, true, 20);
            var format = _capture.WaveFormat;
            _captureBuffer = new BufferedWaveProvider(format) { BufferDuration = TimeSpan.FromSeconds(1), DiscardOnBufferOverflow = true, ReadFully = false };
            ISampleProvider chain = _captureBuffer.ToSampleProvider();
            chain = chain.WaveFormat.Channels switch
            {
                1 => new MonoToStereoSampleProvider(chain),
                2 => chain,
                _ => new MultiplexingSampleProvider([chain], 2), // the first two channels
            };
            if (chain.WaveFormat.SampleRate != Rate)
            {
                chain = new WdlResamplingSampleProvider(chain, Rate);
            }
            _captureChain = chain;
            _capture.DataAvailable += OnCaptured;
            _capture.RecordingStopped += (_, _) =>
            {
                if (!_stopping)
                {
                    _link.SessionFailed(this, loopback ? "Capturing what plays on the device" : "Capturing the input");
                }
            };
            _capture.StartRecording();
        }

        private void OnCaptured(object? sender, WaveInEventArgs e)
        {
            if (_stopping || _captureBuffer is not { } buffer || _captureChain is not { } chain || _udp is not { } udp)
            {
                return;
            }
            buffer.AddSamples(e.Buffer, 0, e.BytesRecorded);
            var chunk = new float[Vban.MaxFrames * Channels];
            int read;
            while (buffer.BufferedBytes > 0 && (read = chain.Read(chunk, 0, chunk.Length)) > 0)
            {
                var max = 0f;
                for (var i = 0; i < read; i++)
                {
                    max = Math.Max(max, Math.Abs(chunk[i]));
                }
                Peak(ref _sendPeak, max);
                _pending.AddRange(chunk.AsSpan(0, read).ToArray());
            }
            var pcm = new byte[Vban.MaxFrames * Channels * 2];
            while (_pending.Count >= Vban.MaxFrames * Channels)
            {
                Vban.FloatToPcm16(_pending.GetRange(0, Vban.MaxFrames * Channels).ToArray(), pcm);
                _pending.RemoveRange(0, Vban.MaxFrames * Channels);
                try
                {
                    var packet = Vban.Encode(_link._sendStream, Rate, Channels, _counter++, pcm);
                    udp.Send(packet, packet.Length, new IPEndPoint(_link._host, _link._port));
                }
                catch (Exception ex) when (ex is SocketException or ObjectDisposedException)
                {
                    return;
                }
            }
        }

        private static float Pcm16Peak(byte[] pcm)
        {
            var max = 0;
            for (var i = 0; i + 1 < pcm.Length; i += 2)
            {
                max = Math.Max(max, Math.Abs((int)BitConverter.ToInt16(pcm, i)));
            }
            return max / 32768f;
        }

        private static void Peak(ref float slot, float value)
        {
            float seen;
            do
            {
                seen = Volatile.Read(ref slot);
                if (value <= seen)
                {
                    return;
                }
            }
            while (Interlocked.CompareExchange(ref slot, value, seen) != seen);
        }

        public void Stop()
        {
            _stopping = true;
            _stop.Cancel();
            if (_capture is { } capture)
            {
                capture.DataAvailable -= OnCaptured;
                Discard(capture.StopRecording, capture);
            }
            if (_output is { } output)
            {
                Discard(output.Stop, output);
            }
            _udp?.Dispose(); // now, so the next session can have the port
            _capture = null;
            _output = null;
            _udp = null;
        }

        /// <summary>Stops and disposes off the caller's thread. Both wait for
        /// NAudio's audio thread, and the caller holds the link's lock.</summary>
        private static void Discard(Action stop, IDisposable device) => _ = Task.Run(() =>
        {
            foreach (var step in new[] { stop, device.Dispose })
            {
                try
                {
                    step();
                }
                catch (Exception)
                {
                    // already stopped or the device went away
                }
            }
        });
    }
}

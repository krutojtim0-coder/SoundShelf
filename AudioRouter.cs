using System.IO;
using NAudio.CoreAudioApi;
using NAudio.Wave;
using NAudio.Wave.SampleProviders;

namespace SoundShelf;

internal sealed record Device(string? Id, string Name);

internal sealed class AudioRouter : IDisposable
{
    public const string Default = "default";
    private readonly MMDeviceEnumerator devices = new();
    private readonly Dictionary<string, PlaybackBus> outputs = [];
    private WasapiCapture? capture;
    private BufferedWaveProvider? captureBuffer;
    private PlaybackBus? microphoneBus;
    private volatile float volume = 0.75f;
    public float Volume { get => volume; set => volume = Math.Clamp(value, 0, 1); }
    public event Action<string>? Faulted;

    public static IReadOnlyList<Device> ListDevices(DataFlow flow)
    {
        using var enumerator = new MMDeviceEnumerator();
        var result = new List<Device>();
        foreach (var device in enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active))
        {
            using (device)
                result.Add(new Device(device.ID, device.FriendlyName));
        }
        return result.OrderBy(device => device.Name).ToArray();
    }

    public void Play(string path, string monitor, string? route, bool listen)
    {
        if (!File.Exists(path))
            throw new FileNotFoundException("Аудиофайл перемещён или удалён.", path);

        var destinations = new List<PlaybackBus>();
        if (route is not null)
            destinations.Add(GetBus(route));

        string? monitorError = null;
        if (route is null || listen)
        {
            try
            {
                var local = GetBus(monitor);
                if (!destinations.Contains(local))
                    destinations.Add(local);
            }
            catch (Exception error) when (destinations.Count > 0)
            {
                monitorError = $"Выход для прослушивания недоступен. {error.Message}";
            }
        }

        var prepared = new List<Track>();
        try
        {
            for (int index = 0; index < destinations.Count; index++)
                prepared.Add(Track.Open(path));
        }
        catch
        {
            foreach (var track in prepared)
                track.Dispose();
            throw;
        }

        for (int index = 0; index < destinations.Count; index++)
            destinations[index].Add(prepared[index]);

        if (monitorError is not null)
            Faulted?.Invoke(monitorError);
    }

    public static TimeSpan DurationOf(string path)
    {
        using var reader = OpenReader(path);
        Adapt(reader.ToSampleProvider());
        return reader.TotalTime;
    }

    public void EnableMicrophone(string input, string route)
    {
        DisableMicrophone();
        var bus = GetBus(route);
        using var device = Resolve(DataFlow.Capture, input);
        var recorder = new WasapiCapture(device, true, 40);

        try
        {
            var buffer = new BufferedWaveProvider(recorder.WaveFormat)
            {
                BufferDuration = TimeSpan.FromMilliseconds(250),
                DiscardOnBufferOverflow = true
            };
            var samples = Adapt(buffer.ToSampleProvider());
            captureBuffer = buffer;
            microphoneBus = bus;
            recorder.DataAvailable += OnCaptureData;
            recorder.RecordingStopped += OnCaptureStopped;
            capture = recorder;
            bus.SetMicrophone(samples);
            recorder.StartRecording();
        }
        catch
        {
            if (ReferenceEquals(capture, recorder))
                DisableMicrophone();
            else
                recorder.Dispose();
            throw;
        }
    }

    public void DisableMicrophone()
    {
        microphoneBus?.SetMicrophone(null);
        microphoneBus = null;
        if (capture is { } recorder)
        {
            capture = null;
            recorder.DataAvailable -= OnCaptureData;
            recorder.RecordingStopped -= OnCaptureStopped;
            recorder.Dispose();
        }
        captureBuffer = null;
    }

    public void StopClips()
    {
        foreach (var bus in outputs.Values)
            bus.StopClips();
    }

    public void Reset()
    {
        DisableMicrophone();
        foreach (var bus in outputs.Values)
            bus.Dispose();
        outputs.Clear();
    }

    public void Dispose()
    {
        Reset();
        devices.Dispose();
    }

    private void OnCaptureData(object? sender, WaveInEventArgs args) =>
        captureBuffer?.AddSamples(args.Buffer, 0, args.BytesRecorded);

    private void OnCaptureStopped(object? sender, StoppedEventArgs args)
    {
        if (ReferenceEquals(sender, capture))
            Faulted?.Invoke($"Микрофон отключился. {args.Exception?.Message}");
    }

    private PlaybackBus GetBus(string id)
    {
        using var device = Resolve(DataFlow.Render, id);
        if (outputs.TryGetValue(device.ID, out var existing))
        {
            if (existing.IsRunning)
                return existing;
            if (ReferenceEquals(existing, microphoneBus))
                DisableMicrophone();
            existing.Dispose();
            outputs.Remove(device.ID);
        }

        var bus = new PlaybackBus(device, () => Volume);
        bus.Faulted += message => Faulted?.Invoke(message);
        outputs.Add(device.ID, bus);
        return bus;
    }

    private MMDevice Resolve(DataFlow flow, string id) => id == Default
        ? devices.GetDefaultAudioEndpoint(flow, Role.Multimedia)
        : devices.GetDevice(id);

    private static WaveStream OpenReader(string path) =>
        System.IO.Path.GetExtension(path).Equals(".wav", StringComparison.OrdinalIgnoreCase)
            ? new WaveFileReader(path)
            : new MediaFoundationReader(path);

    private static ISampleProvider Adapt(ISampleProvider input)
    {
        if (input.WaveFormat.Channels == 1)
            input = new MonoToStereoSampleProvider(input);
        if (input.WaveFormat.Channels != 2)
            throw new NotSupportedException("Поддерживаются моно и стерео.");
        if (input.WaveFormat.SampleRate != PlaybackBus.SampleRate)
            input = new WdlResamplingSampleProvider(input, PlaybackBus.SampleRate);
        return input;
    }

    private sealed class Track(WaveStream reader, ISampleProvider samples) : IDisposable
    {
        public ISampleProvider Samples { get; } = samples;

        public static Track Open(string path)
        {
            var reader = OpenReader(path);
            try
            {
                return new Track(reader, Adapt(reader.ToSampleProvider()));
            }
            catch
            {
                reader.Dispose();
                throw;
            }
        }

        public void Dispose() => reader.Dispose();
    }

    private sealed class PlaybackBus : ISampleProvider, IDisposable
    {
        public const int SampleRate = 48000;
        private readonly WasapiOut player;
        private readonly Func<float> clipVolume;
        private readonly List<Track> tracks = [];
        private readonly object gate = new();
        private float[] scratch = [];
        private ISampleProvider? microphone;
        public WaveFormat WaveFormat { get; } = WaveFormat.CreateIeeeFloatWaveFormat(SampleRate, 2);
        public bool IsRunning => player.PlaybackState == PlaybackState.Playing;
        public event Action<string>? Faulted;

        public PlaybackBus(MMDevice device, Func<float> clipVolume)
        {
            this.clipVolume = clipVolume;
            player = new WasapiOut(device, AudioClientShareMode.Shared, true, 45);
            try
            {
                player.Init(new SampleToWaveProvider16(this));
                player.PlaybackStopped += OnStopped;
                player.Play();
            }
            catch
            {
                player.Dispose();
                throw;
            }
        }

        public void Add(Track track)
        {
            lock (gate)
                tracks.Add(track);
        }

        public void SetMicrophone(ISampleProvider? samples)
        {
            lock (gate)
                microphone = samples;
        }

        public void StopClips()
        {
            lock (gate)
            {
                foreach (var track in tracks)
                    track.Dispose();
                tracks.Clear();
            }
        }

        public int Read(float[] buffer, int offset, int count)
        {
            Array.Clear(buffer, offset, count);
            if (scratch.Length < count)
                scratch = new float[count];

            lock (gate)
            {
                if (microphone is not null)
                    Mix(microphone, buffer, offset, count, 1);

                float volume = clipVolume();
                for (int index = tracks.Count - 1; index >= 0; index--)
                {
                    var track = tracks[index];
                    try
                    {
                        if (Mix(track.Samples, buffer, offset, count, volume) > 0)
                            continue;
                    }
                    catch (Exception error)
                    {
                        Faulted?.Invoke($"Не удалось прочитать аудио. {error.Message}");
                    }
                    tracks.RemoveAt(index);
                    track.Dispose();
                }
            }
            return count;
        }

        private int Mix(ISampleProvider source, float[] target, int offset, int count, float volume)
        {
            int read = source.Read(scratch, 0, count);
            for (int index = 0; index < read; index++)
                target[offset + index] += scratch[index] * volume;
            return read;
        }

        private void OnStopped(object? sender, StoppedEventArgs args)
        {
            if (args.Exception is not null)
                Faulted?.Invoke($"Аудиовыход отключился. {args.Exception.Message}");
        }

        public void Dispose()
        {
            player.PlaybackStopped -= OnStopped;
            player.Dispose();
            StopClips();
        }
    }
}

using System.Diagnostics;
using System.Runtime.InteropServices;
using NAudio.CoreAudioApi;
using NAudio.MediaFoundation;
using NAudio.Wave;

namespace AInauten.Voice.App.Platform;

internal sealed record AudioDevice(string Id, string Name);

internal interface IRecorder : IDisposable
{
    event Action<float[]>? Samples;
    event Action<Exception?>? Stopped;
    void Start();
}

internal static class Microphones
{
    public static List<AudioDevice> List()
    {
        try
        {
            using var devices = new MMDeviceEnumerator();
            return [.. devices.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active).Select(x => new AudioDevice(x.ID, x.FriendlyName))];
        }
        catch (Exception) { return []; }
    }

    /// <summary>Lets the Windows check play a recorded sentence instead of using a microphone.</summary>
    internal static Func<IRecorder>? Substitute { get; set; }

    /// <summary>The chosen microphone, or the Windows default when it is not connected.</summary>
    public static IRecorder Open(string? id)
    {
        if (Substitute is not null) return Substitute();
        using var devices = new MMDeviceEnumerator();
        MMDevice? device = null;
        if (id is not null) try { device = devices.GetDevice(id); if (device.State != DeviceState.Active) device = null; } catch (COMException) { }
        if (device is null && !devices.HasDefaultAudioEndpoint(DataFlow.Capture, Role.Console))
            throw new VoiceException("Es ist kein Mikrofon angeschlossen.", "No microphone is connected.");
        return new Microphone(device ?? devices.GetDefaultAudioEndpoint(DataFlow.Capture, Role.Console));
    }

    /// <summary>Windows denies the microphone with E_ACCESSDENIED when the privacy setting is off.</summary>
    public static Exception Explain(Exception error) => error is UnauthorizedAccessException || error.HResult == unchecked((int)0x80070005)
        ? new MicrophoneDeniedException() : error is VoiceException ? error : new VoiceException("Das Mikrofon konnte nicht gestartet werden. Prüfe, ob es verbunden ist.", "The microphone could not be started. Check that it is connected.");
}

internal sealed class MicrophoneDeniedException() : VoiceException(
    "Windows erlaubt den Zugriff auf das Mikrofon nicht. Schalte ihn in den Windows-Einstellungen ein.",
    "Windows does not allow access to the microphone. Turn it on in Windows Settings.");

internal sealed class Microphone : IRecorder
{
    private readonly WasapiCapture capture;
    public event Action<float[]>? Samples;
    public event Action<Exception?>? Stopped;
    public Microphone(MMDevice device)
    {
        // Windows converts to 16 kHz mono in shared mode.
        capture = new(device, true, 50) { WaveFormat = WaveFormat.CreateIeeeFloatWaveFormat(Audio.Rate, 1) };
        capture.DataAvailable += (_, e) => { if (e.BytesRecorded > 0) Samples?.Invoke(MemoryMarshal.Cast<byte, float>(e.Buffer.AsSpan(0, e.BytesRecorded)).ToArray()); };
        capture.RecordingStopped += (_, e) => Stopped?.Invoke(e.Exception);
    }
    public void Start() => capture.StartRecording();
    public void Dispose() { try { capture.StopRecording(); } catch (Exception) { } capture.Dispose(); }
}

/// <summary>Decodes a local audio or video file with the codecs that Windows ships.</summary>
internal static class MediaFile
{
    public static readonly string[] Extensions = [".wav", ".mp3", ".m4a", ".aac", ".flac", ".ogg", ".opus", ".wma", ".mp4", ".m4v", ".mov", ".mkv", ".webm", ".avi", ".wmv"];

    public static float[] Decode(string path, int maximumSeconds, CancellationToken cancel)
    {
        try
        {
            using var reader = new MediaFoundationReader(path);
            if (reader.TotalTime.TotalSeconds > maximumSeconds + 1) throw TooLong(maximumSeconds);
            using var resampler = new MediaFoundationResampler(reader, WaveFormat.CreateIeeeFloatWaveFormat(Audio.Rate, 1)) { ResamplerQuality = 60 };
            var samples = new List<float>((int)Math.Min(reader.TotalTime.TotalSeconds + 1, maximumSeconds) * Audio.Rate);
            var buffer = new byte[Audio.Rate * 4 * 5];
            int read;
            while ((read = resampler.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancel.ThrowIfCancellationRequested();
                samples.AddRange(MemoryMarshal.Cast<byte, float>(buffer.AsSpan(0, read)));
                if (samples.Count > (maximumSeconds + 1) * Audio.Rate) throw TooLong(maximumSeconds);
            }
            if (samples.Count < Audio.MinimumSamples) throw new VoiceException("In dieser Datei ist kein Ton.", "This file contains no audio.");
            return [.. samples];
        }
        catch (COMException)
        {
            throw new VoiceException("Windows kann diese Datei nicht lesen. Wandle sie zum Beispiel in MP3 oder WAV um.", "Windows cannot read this file. Convert it to MP3 or WAV, for example.");
        }
    }
    private static VoiceException TooLong(int seconds) => new($"Die Datei ist länger als {seconds / 60} Minuten.", $"The file is longer than {seconds / 60} minutes.");
}

/// <summary>Sound of one app (with its child processes), without the microphone and without other apps.</summary>
internal sealed class AppAudio(uint process) : IRecorder
{
    [ComImport, Guid("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        void Initialize(int mode, uint flags, long duration, long period, nint format, nint session);
        uint GetBufferSize(); long GetStreamLatency(); uint GetCurrentPadding();
        [PreserveSig] int IsFormatSupported(int mode, nint format, out nint closest);
        nint GetMixFormat(); void GetDevicePeriod(out long standard, out long minimum);
        void Start(); void Stop(); void Reset(); void SetEventHandle(nint handle);
        [return: MarshalAs(UnmanagedType.IUnknown)] object GetService([In] ref Guid id);
    }
    [ComImport, Guid("C8ADBD64-E71E-48a0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out nint data, out uint frames, out uint flags, out ulong position, out ulong counter);
        void ReleaseBuffer(uint frames);
        uint GetNextPacketSize();
    }
    [ComImport, Guid("72A22D78-CDE4-431D-B8CC-843A71199B6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateOperation { void GetActivateResult(out int result, [MarshalAs(UnmanagedType.IUnknown)] out object? client); }
    [ComImport, Guid("41D949AB-9862-444A-80F6-C261334DA5EB"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IActivateHandler { void ActivateCompleted(IActivateOperation operation); }
    [ComImport, Guid("94ea2b94-e9cc-49e0-c0ff-ee64ca8f5b90"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAgileObject;
    [DllImport("Mmdevapi.dll", CharSet = CharSet.Unicode, PreserveSig = false)]
    private static extern void ActivateAudioInterfaceAsync(string device, ref Guid id, nint parameters, IActivateHandler handler, out IActivateOperation operation);

    private sealed class Handler : IActivateHandler, IAgileObject
    {
        public TaskCompletionSource<IAudioClient> Result { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void ActivateCompleted(IActivateOperation operation)
        {
            operation.GetActivateResult(out var result, out var client);
            if (result >= 0 && client is IAudioClient audio) Result.SetResult(audio);
            else Result.SetException(Marshal.GetExceptionForHR(result) ?? new COMException());
        }
    }

    public event Action<float[]>? Samples;
    public event Action<Exception?>? Stopped;
    private readonly CancellationTokenSource stop = new();
    private Thread? thread;

    public void Start()
    {
        var ready = new TaskCompletionSource();
        thread = new(() => Run(ready)) { IsBackground = true, Name = "App audio" };
        thread.SetApartmentState(ApartmentState.MTA);
        thread.Start();
        try { ready.Task.GetAwaiter().GetResult(); }
        catch (Exception) { throw new VoiceException("Der Ton dieser App konnte nicht aufgenommen werden. Dafür ist Windows 10 ab Version 2004 nötig.", "The sound of this app could not be recorded. This needs Windows 10 version 2004 or later."); }
    }

    private void Run(TaskCompletionSource ready)
    {
        try
        {
            var client = Activate();
            var format = WaveFormat.CreateIeeeFloatWaveFormat(Audio.Rate, 1);
            var pointer = Marshal.AllocHGlobal(Marshal.SizeOf(format));
            try
            {
                Marshal.StructureToPtr(format, pointer, false);
                // Shared mode, loopback, automatic conversion to 16 kHz mono.
                client.Initialize(0, 0x00020000 | 0x80000000 | 0x08000000, 2_000_000, 0, pointer, 0);
            }
            finally { Marshal.FreeHGlobal(pointer); }
            var id = typeof(IAudioCaptureClient).GUID;
            var capture = (IAudioCaptureClient)client.GetService(ref id);
            client.Start();
            ready.SetResult();
            var clock = Stopwatch.StartNew();
            long written = 0;
            TimeSpan asleep = default, last = default;
            long Due() => (long)((clock.Elapsed - asleep).TotalSeconds * Audio.Rate) - written;
            void Silence(long count)
            {
                for (written += count; count > 0; count -= 10 * Audio.Rate) Samples?.Invoke(new float[Math.Min(count, 10 * Audio.Rate)]);
            }
            while (!stop.IsCancellationRequested)
            {
                Thread.Sleep(20);
                // The PC was asleep. The microphone recorded nothing either, so this time does not count.
                if (clock.Elapsed - last > TimeSpan.FromSeconds(10)) asleep += clock.Elapsed - last;
                last = clock.Elapsed;
                while (capture.GetNextPacketSize() > 0)
                {
                    if (capture.GetBuffer(out var data, out var frames, out var flags, out _, out _) < 0) break;
                    var samples = new float[frames];
                    if ((flags & 2) == 0) Marshal.Copy(data, samples, 0, samples.Length);
                    capture.ReleaseBuffer(frames);
                    // A silent app sends no packets. Filling the gap keeps the time line in step with the microphone.
                    var missing = Due() - frames;
                    if (missing > Audio.Rate / 4) Silence(missing);
                    Samples?.Invoke(samples);
                    written += frames;
                }
            }
            client.Stop();
            Silence(Math.Max(0, Due()));
            Stopped?.Invoke(null);
        }
        catch (Exception error) { if (!ready.TrySetException(error)) Stopped?.Invoke(error); }
    }

    private unsafe IAudioClient Activate()
    {
        // AUDIOCLIENT_ACTIVATION_PARAMS: process loopback, this process tree. Wrapped in a PROPVARIANT blob.
        var parameters = stackalloc int[3] { 1, (int)process, 0 };
        var variant = stackalloc byte[24];
        new Span<byte>(variant, 24).Clear();
        *(ushort*)variant = 65;
        *(int*)(variant + 8) = 12;
        *(nint*)(variant + 16) = (nint)parameters;
        var id = typeof(IAudioClient).GUID;
        var handler = new Handler();
        ActivateAudioInterfaceAsync(@"VAD\Process_Loopback", ref id, (nint)variant, handler, out _);
        if (!handler.Result.Task.Wait(5000)) throw new TimeoutException();
        return handler.Result.Task.Result;
    }

    public void Dispose() { stop.Cancel(); if (thread != Thread.CurrentThread) thread?.Join(2000); }

    /// <summary>Apps with a visible window that can be chosen as a meeting source.</summary>
    public static List<(uint Id, string Name)> Candidates() => [.. Running().Select(x => (x.Id, AppNames.Display(x.Path))).DistinctBy(x => x.Item2).OrderBy(x => x.Item2)];
    public static List<string> CandidateFiles() => [.. Running().Select(x => Path.GetFileName(x.Path).ToLowerInvariant()).Distinct().Order()];

    private static List<(uint Id, string Path)> Running()
    {
        var result = new List<(uint, string)>();
        foreach (var x in Process.GetProcesses())
            using (x)
                try
                {
                    if (x.MainWindowHandle == 0 || x.Id == Environment.ProcessId || Native.ProcessPath((uint)x.Id) is not { } path) continue;
                    if (Path.GetFileName(path).ToLowerInvariant() is "explorer.exe" or "applicationframehost.exe" or "textinputhost.exe" or "systemsettings.exe") continue;
                    result.Add(((uint)x.Id, path));
                }
                catch (Exception) { }
        return result;
    }
}

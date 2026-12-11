using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Material.Icons;
using Hakata.Infrastructure;
using Hakata.Models;
using Hakata.Services;

namespace Hakata.ViewModels;

/// <summary>
/// Dictation: one button, two steps — the first press records, the second sends the recording
/// to the provider, whose text lands in the source box.
/// </summary>
public sealed partial class DictationViewModel : Observable, IDisposable
{
    readonly IAudioRecorder recorder;
    readonly ISpeechProvider provider;
    readonly TranslationCoordinator coordinator;
    readonly AppSettings settings;
    readonly Action<string> status;
    readonly Action<bool> setError;
    readonly Action<string> appendToInput;
    readonly Action<double> addCost;
    readonly Action<string?>? statusDetail;
    readonly Action<int?>? settingsTab;

    public DictationViewModel(IAudioRecorder recorder, ISpeechProvider provider, TranslationCoordinator coordinator,
        AppSettings settings, Action<string> status, Action<bool> setError, Action<string> appendToInput, Action<double> addCost,
        Action<string?>? statusDetail = null, Action<int?>? settingsTab = null)
    {
        this.recorder = recorder;
        this.provider = provider;
        this.coordinator = coordinator;
        this.settings = settings;
        this.status = status;
        this.setError = setError;
        this.appendToInput = appendToInput;
        this.addCost = addCost;
        this.statusDetail = statusDetail;
        this.settingsTab = settingsTab;
    }

    [ObservableProperty] private bool isRecording;
    [ObservableProperty] private bool isTranscribing;
    CancellationTokenSource? cts;
    DateTimeOffset recordingStarted;

    public MaterialIconKind MicIcon => IsRecording ? MaterialIconKind.Stop
        : IsTranscribing ? MaterialIconKind.CloudUpload
        : MaterialIconKind.Microphone;
    public string MicLabel => IsRecording ? "Stop" : "Speak";
    public string MicTip => IsRecording
        ? "Stop recording and transcribe it into the source box"
        : IsTranscribing ? "Uploading the recording to the speech provider"
        : "Dictate the source text: press to record, press again to transcribe";

    /// <summary>The button is inert while the take is uploading, so it must not look pressable.</summary>
    public bool MicEnabled => !IsTranscribing;

    partial void OnIsRecordingChanged(bool value) => Notify(nameof(MicIcon), nameof(MicLabel), nameof(MicTip));

    partial void OnIsTranscribingChanged(bool value) =>
        Notify(nameof(MicIcon), nameof(MicLabel), nameof(MicTip), nameof(MicEnabled));

    void MicUnavailable(Exception ex)
    {
        status("Microphone unavailable: " + ex.Message);
        setError(true);
    }

    [RelayCommand]
    async Task ToggleMic()
    {
        if (IsTranscribing) return;
        if (IsRecording)
        {
            await TranscribeRecordingAsync();
            return;
        }
        try
        {
            recorder.Start();
            setError(false);
            recordingStarted = DateTimeOffset.UtcNow;
            IsRecording = true;
            status("Recording — press Stop to transcribe");
        }
        catch (Exception ex)
        {
            MicUnavailable(ex);
        }
    }

    /// <summary>The endpoint an upload goes to, or null when the settings hold an unparsable URL —
    /// naming it in an error must never throw inside the error handler.</summary>
    string? RequestUrl() => ProviderErrors.SafeUrl(() =>
        ProviderUrls.OrOverride(settings.SpeechUrl, ProviderUrls.AudioUrl(settings.SpeechRoute.BaseUrl)));

    async Task TranscribeRecordingAsync()
    {
        IsRecording = false;
        byte[] wav;
        try
        {
            wav = recorder.Stop();
        }
        catch (Exception ex)
        {
            MicUnavailable(ex);
            return;
        }

        if (wav.Length <= Wav.HeaderBytes)
        {
            status("Nothing recorded");
            return;
        }

        var nextCts = new CancellationTokenSource();
        var oldCts = Interlocked.Exchange(ref cts, nextCts);
        oldCts?.Dispose();
        var ct = nextCts.Token;
        try
        {
            IsTranscribing = true;
            var model = settings.EffectiveSpeechModel;
            status(model.Length > 0 ? $"Transcribing with {model}…" : "Transcribing…");
            var text = await coordinator.TrackAsync(() => provider.TranscribeAsync(wav, ct, addCost));
            if (text.Length == 0)
            {
                status("No speech recognised");
                return;
            }
            // dictation extends what is already typed instead of throwing it away
            appendToInput(text);
            status("Transcribed");
        }
        catch (OperationCanceledException)
        {
            status(ct.IsCancellationRequested ? "Transcription cancelled" : "Transcription timed out");
        }
        catch (HttpRequestException ex) when (ex.StatusCode == HttpStatusCode.NotFound)
        {
            // the provider answered: it just has no transcription route there, so name it and point at the fix
            status($"No transcription endpoint at {RequestUrl()} — set one under Settings → Speech to text.");
            setError(true);
            statusDetail?.Invoke(ex.Message);
            settingsTab?.Invoke(ProviderErrors.SpeechTab);
        }
        catch (Exception ex)
        {
            // a status line that names the fix; the raw provider detail stays on the tooltip
            status(ProviderErrors.StatusMessage(ex, "Transcription", RequestUrl()));
            setError(true);
            statusDetail?.Invoke(ex.Message);
            settingsTab?.Invoke(ProviderErrors.SettingsTabFor(ex));
        }
        finally
        {
            IsTranscribing = false;
        }
    }

    /// <summary>Called once a second by the window's timer so the status line shows how long the take has been rolling.</summary>
    public void TickRecording()
    {
        if (!IsRecording) return;
        var elapsed = DateTimeOffset.UtcNow - recordingStarted;
        status($"Recording — {elapsed:m\\:ss} — press Stop to transcribe");
    }

    /// <summary>Esc while recording drops the take: the user asked to stop, not to upload.</summary>
    public void DiscardRecording()
    {
        IsRecording = false;
        try { recorder.Stop(); } catch (Exception) { /* the device is gone either way */ }
        status("Recording discarded");
    }

    /// <summary>Drops an upload already in flight, so its transcript cannot land after the box was cleared.</summary>
    public void Cancel()
    {
        try { cts?.Cancel(); } catch (ObjectDisposedException) { }
    }

    public void Dispose()
    {
        var prev = Interlocked.Exchange(ref cts, null);
        if (prev is null) return;
        try { prev.Cancel(); } catch (ObjectDisposedException) { }
        prev.Dispose();
    }
}

using System;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Collections;
using UnityEngine;
using UnityEngine.Android;

public class MetaSTTManager : MonoBehaviour
{
    [Header("TCP Server Config")]
    [SerializeField] private string serverIP = "192.168.1.156";
    [SerializeField] private int serverPort = 9999;

    [Header("Recording Settings")]
    [SerializeField] private int recordingDuration = 5;
    [SerializeField] private int sampleRate = 16000;
    [SerializeField] private int wakeWordCheckInterval = 2;

    private bool _micPermissionGranted = false;
    private bool _isRecording = false;

    // Thread-safe result flag
    private bool _wakeResult = false;
    private bool _wakeCheckDone = false;

    // ─────────────────────────────────────────────
    void Start()
    {
        RequestMicPermission();
    }

    void OnDestroy()
    {
        Microphone.End(null);
    }

    // ─────────────────────────────────────────────
    // PERMISSIONS
    // ─────────────────────────────────────────────

    private void RequestMicPermission()
    {
        if (Permission.HasUserAuthorizedPermission(Permission.Microphone))
        {
            _micPermissionGranted = true;
            StartWakeWordListening();
        }
        else
        {
            var callbacks = new PermissionCallbacks();
            callbacks.PermissionGranted += (perm) =>
            {
                _micPermissionGranted = true;
                Debug.Log("[STT] Mic permission granted.");
                StartWakeWordListening();
            };
            callbacks.PermissionDenied += (perm) =>
            {
                Debug.LogError("[STT] Mic permission denied.");
            };
            Permission.RequestUserPermission(Permission.Microphone, callbacks);
        }
    }

    // ─────────────────────────────────────────────
    // WAKE WORD LOOP
    // ─────────────────────────────────────────────

    private void StartWakeWordListening()
    {
        Debug.Log("[STT] Listening for wake word 'Hey Meta'...");
        StartCoroutine(WakeWordLoop());
    }

    private IEnumerator WakeWordLoop()
    {
        while (true)
        {
            // Skip if already recording a command
            if (_isRecording)
            {
                yield return new WaitForSeconds(0.5f);
                continue;
            }

            // Record short chunk for wake word
            Debug.Log("[STT] Checking for wake word...");
            AudioClip wakeClip = Microphone.Start(null, false, wakeWordCheckInterval, sampleRate);
            yield return new WaitForSeconds(wakeWordCheckInterval);
            Microphone.End(null);

            byte[] wavData = AudioClipToWav(wakeClip);

            // Reset flags
            _wakeResult = false;
            _wakeCheckDone = false;

            // Send to server on background thread
            Thread wakeThread = new Thread(() =>
            {
                _wakeResult = CheckWakeWord(wavData);
                _wakeCheckDone = true;
            });
            wakeThread.IsBackground = true;
            wakeThread.Start();

            // Wait for thread to finish WITHOUT blocking main thread
            yield return new WaitUntil(() => _wakeCheckDone);

            if (_wakeResult)
            {
                Debug.Log("[STT] ✅ Wake word detected! Recording command...");
                yield return StartCoroutine(RecordCommand());
            }
            else
            {
                Debug.Log("[STT] Wake word not detected. Listening again...");
            }
        }
    }

    // ─────────────────────────────────────────────
    // COMMAND RECORDING
    // ─────────────────────────────────────────────

    private IEnumerator RecordCommand()
    {
        _isRecording = true;

        AudioClip commandClip = Microphone.Start(null, false, recordingDuration, sampleRate);
        Debug.Log("[STT] Recording your command...");
        yield return new WaitForSeconds(recordingDuration);
        Microphone.End(null);

        Debug.Log("[STT] Command recorded. Sending for transcription...");
        byte[] wavData = AudioClipToWav(commandClip);

        // Send on background thread — fire and forget
        Thread sendThread = new Thread(() => SendAudioForTranscription(wavData));
        sendThread.IsBackground = true;
        sendThread.Start();

        // Wait for transcription to come back
        yield return new WaitForSeconds(3f);

        _isRecording = false;
        Debug.Log("[STT] Ready. Say 'Hey Meta' again...");
    }

    // ─────────────────────────────────────────────
    // TCP — WAKE WORD CHECK
    // ─────────────────────────────────────────────

    private bool CheckWakeWord(byte[] audioData)
    {
        try
        {
            using (TcpClient client = new TcpClient())
            {
                client.Connect(serverIP, serverPort);
                client.SendTimeout = 5000;
                client.ReceiveTimeout = 10000;

                using (NetworkStream stream = client.GetStream())
                {
                    // Send mode
                    byte[] modeBytes = Encoding.UTF8.GetBytes("WAKE\n");
                    stream.Write(modeBytes, 0, modeBytes.Length);

                    // Send size header + audio
                    byte[] sizeHeader = BitConverter.GetBytes(audioData.Length);
                    stream.Write(sizeHeader, 0, sizeHeader.Length);
                    stream.Write(audioData, 0, audioData.Length);

                    // Read YES/NO
                    byte[] buffer = new byte[16];
                    int bytesRead = stream.Read(buffer, 0, buffer.Length);
                    string response = Encoding.UTF8.GetString(buffer, 0, bytesRead).Trim();
                    Debug.Log($"[TCP Wake] Response: {response}");

                    return response == "YES";
                }
            }
        }
        catch (Exception e)
        {
            Debug.LogError($"[TCP Wake] Error: {e.Message}");
            return false;
        }
    }

    // ─────────────────────────────────────────────
    // TCP — TRANSCRIPTION
    // ─────────────────────────────────────────────

    private void SendAudioForTranscription(byte[] audioData)
    {
        try
        {
            using (TcpClient client = new TcpClient())
            {
                client.Connect(serverIP, serverPort);
                client.SendTimeout = 5000;
                client.ReceiveTimeout = 15000;

                using (NetworkStream stream = client.GetStream())
                {
                    // Send mode
                    byte[] modeBytes = Encoding.UTF8.GetBytes("TEXT\n");
                    stream.Write(modeBytes, 0, modeBytes.Length);

                    // Send size header + audio
                    byte[] sizeHeader = BitConverter.GetBytes(audioData.Length);
                    stream.Write(sizeHeader, 0, sizeHeader.Length);
                    stream.Write(audioData, 0, audioData.Length);
                    Debug.Log($"[TCP] Sent {audioData.Length} bytes for transcription.");

                    // Read transcription
                    byte[] buffer = new byte[4096];
                    int bytesRead = stream.Read(buffer, 0, buffer.Length);
                    string transcription = Encoding.UTF8.GetString(buffer, 0, bytesRead).Trim();
                    Debug.Log($"[TCP] ✅ Transcription → {transcription}");
                }
            }
        }
        catch (Exception e)
        {
            Debug.LogError($"[TCP] Transcription error: {e.Message}");
        }
    }

    // ─────────────────────────────────────────────
    // WAV ENCODER
    // ─────────────────────────────────────────────

    private byte[] AudioClipToWav(AudioClip clip)
    {
        float[] samples = new float[clip.samples * clip.channels];
        clip.GetData(samples, 0);

        Int16[] intData = new Int16[samples.Length];
        for (int i = 0; i < samples.Length; i++)
            intData[i] = (short)(samples[i] * 32767);

        byte[] bytesData = new byte[intData.Length * 2];
        Buffer.BlockCopy(intData, 0, bytesData, 0, bytesData.Length);

        using (var memStream = new System.IO.MemoryStream())
        using (var writer = new System.IO.BinaryWriter(memStream))
        {
            int byteRate = sampleRate * clip.channels * 2;

            writer.Write(Encoding.ASCII.GetBytes("RIFF"));
            writer.Write(36 + bytesData.Length);
            writer.Write(Encoding.ASCII.GetBytes("WAVE"));
            writer.Write(Encoding.ASCII.GetBytes("fmt "));
            writer.Write(16);
            writer.Write((short)1);
            writer.Write((short)clip.channels);
            writer.Write(sampleRate);
            writer.Write(byteRate);
            writer.Write((short)(clip.channels * 2));
            writer.Write((short)16);
            writer.Write(Encoding.ASCII.GetBytes("data"));
            writer.Write(bytesData.Length);
            writer.Write(bytesData);

            return memStream.ToArray();
        }
    }
}

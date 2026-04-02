using UnityEngine;
using System.Collections;
using Meta.XR;
using UnityEngine.XR;


public class QuestPassthroughStreamer : MonoBehaviour
{
    public enum ZoomLevel { Zoom1x = 0, Zoom1_5x = 1, Zoom2x = 2 }


    [Header("Streaming Settings")]
    [SerializeField] private PassthroughCameraAccess passthroughCamera;
    [SerializeField] private int    width    = 640;
    [SerializeField] private int    height   = 480;
    [SerializeField] private int    fps      = 30;
    [SerializeField] private int    bitrate  = 4_000_000;
    [SerializeField] private int    rtspPort = 8554;


    [Header("Zoom")]
    [SerializeField] private ZoomLevel currentZoom = ZoomLevel.Zoom1x;


    private Texture2D        buffer;
    private AndroidJavaClass plugin;
    private bool             encoderInitialized = false;


    private static readonly float[] ZoomUVScale = { 1.0f, 0.667f, 0.5f };


    void Awake()
    {
        if (passthroughCamera == null)
            passthroughCamera = FindAnyObjectByType<PassthroughCameraAccess>(FindObjectsInactive.Include);


        plugin = new AndroidJavaClass("com.siddu.streamer.H264EncoderSender");
        // host param is ignored — Quest IS the server now
        plugin.CallStatic("initialize", width, height, "0.0.0.0", rtspPort, bitrate, fps);
        encoderInitialized = true;


        Debug.Log($"[RTSP] Server started. Connect: rtsp://<quest-ip>:{rtspPort}/stream");
    }


    IEnumerator Start()
    {
        buffer = new Texture2D(width, height, TextureFormat.RGB24, false);
        StartCoroutine(CaptureLoop());


        while (passthroughCamera == null || !passthroughCamera.IsPlaying)
        {
            SendHeartbeatPose();
            yield return new WaitForSeconds(1f);
        }


        Debug.Log("[RTSP] Passthrough ready — streaming.");
    }


    IEnumerator CaptureLoop()
    {
        while (true)
        {
            yield return new WaitForEndOfFrame();


            if (passthroughCamera == null || !passthroughCamera.IsPlaying) continue;
            Texture sourceTex = passthroughCamera.GetTexture();
            if (sourceTex == null) continue;


            float uvScale  = ZoomUVScale[(int)currentZoom];
            float uvOffset = (1f - uvScale) / 2f;
            float scaleX   = -uvScale;
            float offsetX  =  uvOffset + uvScale;
            float scaleY   = -uvScale;
            float offsetY  =  uvOffset + uvScale;


            RenderTexture rt = RenderTexture.GetTemporary(width, height, 0, RenderTextureFormat.ARGB32);
            Graphics.Blit(sourceTex, rt, new Vector2(scaleX, scaleY), new Vector2(offsetX, offsetY));


            RenderTexture prev = RenderTexture.active;
            RenderTexture.active = rt;
            buffer.ReadPixels(new Rect(0, 0, width, height), 0, 0);
            buffer.Apply();
            RenderTexture.active = prev;
            RenderTexture.ReleaseTemporary(rt);


            byte[] raw = buffer.GetRawTextureData();


            InputDevice head = InputDevices.GetDeviceAtXRNode(XRNode.Head);
            head.TryGetFeatureValue(CommonUsages.devicePosition, out Vector3 pos);
            head.TryGetFeatureValue(CommonUsages.deviceRotation, out Quaternion rot);


            if (encoderInitialized)
                plugin.CallStatic("sendFrameWithPose", raw,
                    pos.x, pos.y, pos.z,
                    rot.x, rot.y, rot.z, rot.w);
        }
    }


    private void SendHeartbeatPose()
    {
        InputDevice head = InputDevices.GetDeviceAtXRNode(XRNode.Head);
        head.TryGetFeatureValue(CommonUsages.devicePosition, out Vector3 pos);
        head.TryGetFeatureValue(CommonUsages.deviceRotation, out Quaternion rot);
        if (encoderInitialized)
            plugin.CallStatic("sendFrameWithPose", new byte[0],
                pos.x, pos.y, pos.z, rot.x, rot.y, rot.z, rot.w);
    }


    public void SetZoomLevel(ZoomLevel level)
    {
        if (level == currentZoom) return;
        currentZoom = level;
        Debug.Log($"[RTSP] Zoom -> {currentZoom}");
    }


    void OnDestroy()
    {
        if (encoderInitialized)
        {
            plugin.CallStatic("close");
            Debug.Log("[RTSP] Server closed.");
        }
    }
}




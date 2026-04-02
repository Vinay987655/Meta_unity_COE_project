using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using Newtonsoft.Json.Linq;
using TMPro;
using UnityEngine;

// ============================================================
//  XRProjectionAndAnchoring
//
//  SWEEP ARROW PER CLASS:
//  ─────────────────────────────────────────────────────────
//  machine  → HORIZONTAL arc, sweeps RIGHT (arc lies flat, like
//             turning a valve handle left/right when seen from above)
//
//  roller   → VERTICAL arc, sweeps RIGHT   (arc faces camera,
//             like a roller rotating around a horizontal axis)
//
//  roll     → VERTICAL arc, sweeps RIGHT   (same as roller)
//
//  key      → VERTICAL arc, sweeps UPWARD  (arc starts at bottom,
//             sweeps 180° upward — like pushing a key up)
//
//  all others → flat directional arrow (unchanged)
// ============================================================
public class XRProjectionAndAnchoring : MonoBehaviour
{
    // ══ Sweep plane and start-direction enums ════════════════
    public enum SweepPlane    { Horizontal, Vertical }
    public enum SweepStartDir { Right, Bottom }

    [System.Serializable]
    public class ClassSweepConfig
    {
        public string        className = "machine";
        public SweepPlane    plane     = SweepPlane.Horizontal;
        public SweepStartDir startDir  = SweepStartDir.Right;
        public bool          clockwise = true;
        public float         sweepDeg  = 180f;
    }

    // ══ Inspector ═══════════════════════════════════════════
    [Header("Network mode")]
    public bool   useClientMode = true;
    public string serverIp      = "192.168.1.156";
    public int    serverPort    = 8555;

    [Header("Camera intrinsics (pixels)")]
    public float fx = 600f, fy = 600f, cx = 320f, cy = 240f;

    [Header("Filtering & Matching")]
    [Range(0f,1f)] public float minConfidence     = 0.25f;
    [Range(0f,1f)] public float nmsIoU            = 0.45f;
    [Range(0f,1f)] public float matchIoUThreshold = 0.3f;
    public float matchPixelDistance = 100f;

    [Header("Tracking & Lifetimes")]
    public int   framesToConfirm    = 2;
    public int   framesToExpire     = 12;
    public float expireSeconds      = 3.0f;
    public float mergeWorldDistance = 0.2f;

    [Header("Smoothing & Visuals")]
    [Range(0.01f,1f)] public float positionSmooth = 0.3f;
    [Range(0.01f,1f)] public float sizeSmooth     = 0.3f;
    public float fallbackDepth  = 2.0f;
    public float minWorldSize   = 0.1f;
    public Color boxColor       = Color.green;
    public Color labelColor     = Color.yellow;
    public float labelYOffset   = 0.1f;
    public bool  debugDrawRays  = true;

    [Header("Standard Arrow (non-sweep classes)")]
    public float arrowWorldLength = 0.15f;
    public float arrowWorldWidth  = 0.015f;
    public float arrowHeadRatio   = 0.35f;
    public float arrowOffsetRight = 0.08f;

    // ── Per-class sweep configs ──────────────────────────────
    [Header("Per-Class Sweep Configs  (add/edit freely)")]
    public ClassSweepConfig[] classSweepConfigs = new ClassSweepConfig[]
    {
        // machine / valve : HORIZONTAL, clockwise (handle sweeps right)
        new ClassSweepConfig { className="machine", plane=SweepPlane.Horizontal,
                               startDir=SweepStartDir.Right,  clockwise=true,  sweepDeg=180f },
        // roller : VERTICAL, clockwise (roller surface moves right-and-up)
        new ClassSweepConfig { className="roller",  plane=SweepPlane.Vertical,
                               startDir=SweepStartDir.Right,  clockwise=true,  sweepDeg=180f },
        // roll : same as roller
        new ClassSweepConfig { className="roll",    plane=SweepPlane.Vertical,
                               startDir=SweepStartDir.Right,  clockwise=true,  sweepDeg=180f },
        // key : VERTICAL, starts at bottom, sweeps upward 180°
        new ClassSweepConfig { className="key",     plane=SweepPlane.Vertical,
                               startDir=SweepStartDir.Bottom, clockwise=false, sweepDeg=180f },
    };

    [Header("Animated Sweep Shared Settings")]
    public Color sweepColor         = new Color(1f, 0.45f, 0f);
    public float sweepCycleSec      = 1.4f;
    public float sweepPauseSec      = 0.4f;
    public float sweepRadiusFactor  = 0.55f;
    public int   sweepSegments      = 48;
    public float sweepLineWidth     = 0.008f;
    public float sweepArrowHeadSize = 0.025f;
    public bool  showGhostArc       = true;
    public Color ghostArcColor      = new Color(1f, 0.6f, 0.1f, 0.2f);

    [Header("Description Display")]
    public Color descriptionTextColor = Color.white;
    public Color descriptionBgColor   = new Color(0,0,0,0.7f);
    public float descriptionYOffset   = 0.3f;
    public float descriptionTextSize  = 1.5f;
    public float descriptionBgPadding = 0.2f;

    [Header("Language Display")]
    public bool showKannada       = true;
    public bool showEnglish       = true;
    public bool showBothLanguages = false;

    [Header("TextMeshPro")]
    public TMP_FontAsset kannadaFont;
    public float         textSize = 2.0f;

    [Header("Adaptive Zoom")]
    public bool enableAdaptiveZoom = true;
    public int  badFramesTo1_5x   = 30;
    public int  badFramesTo2x     = 60;
    public int  goodFramesTo1x    = 60;

    // ══ Internals ════════════════════════════════════════════
    private QuestPassthroughStreamer _streamer;
    private int _consecutiveBadFrames = 0, _consecutiveGoodFrames = 0;
    private QuestPassthroughStreamer.ZoomLevel _currentZoom =
        QuestPassthroughStreamer.ZoomLevel.Zoom1x;

    private TcpClient     _client;
    private NetworkStream _stream;
    private TcpListener   _listener;
    private StringBuilder _recvBuffer = new StringBuilder();
    private Camera        _mainCam;

    private Dictionary<int,Track>  _tracks             = new Dictionary<int,Track>();
    private Dictionary<string,int> _serverKeyToTrackId = new Dictionary<string,int>();
    private int _nextTrackId = 1, _frameCounter = 0;

    private List<VisualObject> _visualPool    = new List<VisualObject>();
    private List<VisualObject> _activeVisuals = new List<VisualObject>();

    private GameObject _sanityCube;
    private bool       _isConnected = false;
    public  bool HasActiveTracks => _tracks.Count > 0;

    // ── sweep config lookup ──────────────────────────────────
    ClassSweepConfig GetSweepConfig(string label)
    {
        string lo = label.ToLower().Trim();
        foreach (var c in classSweepConfigs)
            if (c.className.ToLower().Trim() == lo) return c;
        return null;
    }

    // ════════════════════════════════════════════════════════
    //  LIFECYCLE
    // ════════════════════════════════════════════════════════
    void Awake()
    {
        _mainCam = Camera.main;
        if (_mainCam == null) Debug.LogWarning("[XRA] No Main Camera.");
        _sanityCube = GameObject.CreatePrimitive(PrimitiveType.Cube);
        _sanityCube.name = "SanityCube";
        if (_mainCam != null)
            _sanityCube.transform.position =
                _mainCam.transform.position + _mainCam.transform.forward * 2f + Vector3.up * 0.3f;
        _sanityCube.transform.localScale = Vector3.one * 0.25f;
        _sanityCube.AddComponent<RotatingCube>();
        if (kannadaFont == null) Debug.LogWarning("[XRA] No Kannada font.");
        _streamer = GetComponent<QuestPassthroughStreamer>()
                    ?? FindObjectOfType<QuestPassthroughStreamer>();
        if (_streamer == null) Debug.LogWarning("[XRA] QuestPassthroughStreamer not found.");
    }

    void Start()
    {
        if (useClientMode) StartCoroutine(ConnectToServer_ClientMode());
        else               StartCoroutine(StartListener_ServerMode());
    }

    void Update()
    {
        if (!_isConnected) return;
        SmoothAllTracks();
        UpdateAllVisuals();
        ExpireTracksByTime();
        MergeCloseTracks();
    }

    void OnValidate() { if (Application.isPlaying && _isConnected) UpdateLanguageSettings(); }

    // ════════════════════════════════════════════════════════
    //  SMOOTHING
    // ════════════════════════════════════════════════════════
    void SmoothAllTracks()
    {
        float dt = Time.deltaTime * 60f;
        foreach (var t in _tracks.Values)
        {
            t.smoothedWorldPos = Vector3.Lerp(t.smoothedWorldPos, t.targetWorldPos, positionSmooth*dt);
            t.smoothedWorldW   = Mathf.Lerp(t.smoothedWorldW,    t.targetWorldW,   sizeSmooth*dt);
            t.smoothedWorldH   = Mathf.Lerp(t.smoothedWorldH,    t.targetWorldH,   sizeSmooth*dt);
        }
    }

    void UpdateAllVisuals()
    {
        foreach (var t in _tracks.Values)
        {
            if (t.seenCount >= framesToConfirm && t.visuals == null) CreateVisualsForTrack(t);
            if (t.visuals != null) UpdateVisualFromTrack(t);
        }
    }

    void MergeCloseTracks()
    {
        var ids = _tracks.Keys.ToList();
        for (int i = 0; i < ids.Count; i++)
        {
            if (!_tracks.ContainsKey(ids[i])) continue;
            var t1 = _tracks[ids[i]];
            for (int j = i+1; j < ids.Count; j++)
            {
                if (!_tracks.ContainsKey(ids[j])) continue;
                var t2 = _tracks[ids[j]];
                if (t1.label != t2.label) continue;
                if (Vector3.Distance(t1.smoothedWorldPos, t2.smoothedWorldPos) < mergeWorldDistance)
                {
                    t1.seenCount     = Mathf.Max(t1.seenCount,    t2.seenCount);
                    t1.lastSeenTime  = Mathf.Max(t1.lastSeenTime, t2.lastSeenTime);
                    t1.lastSeenFrame = Mathf.Max(t1.lastSeenFrame,t2.lastSeenFrame);
                    if (t2.visuals != null) ReturnVisualToPool(t2.visuals);
                    _tracks.Remove(t2.id);
                }
            }
        }
    }

    // ════════════════════════════════════════════════════════
    //  NETWORKING
    // ════════════════════════════════════════════════════════
    IEnumerator ConnectToServer_ClientMode()
    {
        while (true)
        {
            bool connected = false;
            _client = new TcpClient(); _client.NoDelay = true;
            IAsyncResult ar = null;
            try { ar = _client.BeginConnect(serverIp, serverPort, null, null); }
            catch (Exception ex) { Debug.LogWarning("[XRA] " + ex.Message); }
            if (ar != null)
            {
                float t0 = Time.time;
                while (!ar.IsCompleted && Time.time-t0 < 5f) yield return null;
                if (ar.IsCompleted)
                    try { _client.EndConnect(ar); _stream = _client.GetStream(); connected = true; }
                    catch (Exception ex) { Debug.LogWarning("[XRA] " + ex.Message); }
                else _client.Close();
            }
            if (connected)
            {
                _isConnected = true;
                var rl = ReadLoop(); while (rl.MoveNext()) yield return rl.Current;
                _isConnected = false;
            }
            else { try { _client?.Close(); } catch { } _client = null; yield return new WaitForSeconds(2f); }
        }
    }

    IEnumerator StartListener_ServerMode()
    {
        try { _listener = new TcpListener(IPAddress.Any, serverPort); _listener.Start(1); }
        catch (Exception e) { Debug.LogError(e.Message); yield break; }
        while (true)
        {
            if (_listener.Pending())
            {
                bool ok = false;
                try { _client = _listener.AcceptTcpClient(); _client.NoDelay = true;
                      _stream = _client.GetStream(); ok = true; } catch { }
                if (ok) { _isConnected = true; var rl = ReadLoop();
                           while (rl.MoveNext()) yield return rl.Current; _isConnected = false; }
            }
            yield return null;
        }
    }

    IEnumerator ReadLoop()
    {
        byte[] buf = new byte[65536];
        while (_client != null && _client.Connected)
        {
            _frameCounter++;
            try
            {
                if (_stream != null && _stream.DataAvailable)
                {
                    int n = _stream.Read(buf, 0, buf.Length);
                    if (n > 0)
                    {
                        _recvBuffer.Append(Encoding.UTF8.GetString(buf, 0, n));
                        string all = _recvBuffer.ToString();
                        int nl = all.LastIndexOf('\n');
                        if (nl >= 0)
                        {
                            foreach (var msg in all.Substring(0,nl).Split('\n'))
                            { var t = msg.Trim(); if (!string.IsNullOrEmpty(t)) ProcessDetectionJson(t); }
                            _recvBuffer = new StringBuilder(all.Substring(nl+1));
                        }
                    }
                }
            }
            catch (Exception e) { Debug.LogWarning("[XRA] " + e.Message); break; }
            yield return null;
        }
        _isConnected = false;
        try { _stream?.Close(); } catch { }
        try { _client?.Close(); } catch { }
        _stream = null; _client = null;
    }

    // ════════════════════════════════════════════════════════
    //  JSON PARSING
    // ════════════════════════════════════════════════════════
    void ProcessDetectionJson(string json)
    {
        try
        {
            var jo = JObject.Parse(json);
            if (jo["detections"] == null) { UpdateAdaptiveZoom(null); return; }

            var dets = new List<Det>();
            foreach (var d in jo["detections"])
            {
                string label   = d["class_name"]         != null ? (string)d["class_name"]         : "object";
                string labelKn = d["class_name_kannada"] != null ? (string)d["class_name_kannada"] : label;
                float  conf    = d["confidence"]         != null ? (float)d["confidence"]          : 0f;
                int    srvId   = d["track_id"]           != null ? (int)d["track_id"]              : -1;
                string desc    = d["description"]        != null ? (string)d["description"]        : "";
                string sym     = d["symbol_type"]        != null ? (string)d["symbol_type"]        : "arrow";
                if (conf < minConfidence) continue;

                if (sym == "circular_arrow")
                {
                    float bCx=(float)d["bbox"][0], bCy=(float)d["bbox"][1], bR=(float)d["bbox"][2];
                    var arcPts = new List<Vector2>();
                    if (d["arc_points"] != null)
                        foreach (var pt in d["arc_points"])
                            arcPts.Add(new Vector2((float)pt[0],(float)pt[1]));
                    Vector2 ahTip=Vector2.zero, ahL=Vector2.zero, ahR=Vector2.zero;
                    if (d["arrowhead"] != null)
                    {
                        ahTip=new Vector2((float)d["arrowhead"]["tip"][0],  (float)d["arrowhead"]["tip"][1]);
                        ahL  =new Vector2((float)d["arrowhead"]["left"][0], (float)d["arrowhead"]["left"][1]);
                        ahR  =new Vector2((float)d["arrowhead"]["right"][0],(float)d["arrowhead"]["right"][1]);
                    }
                    string action = d["action"]!=null?(string)d["action"]:"turn_on";
                    dets.Add(new Det {
                        x1=bCx-bR,y1=bCy-bR,x2=bCx+bR,y2=bCy+bR,
                        label=label,labelKannada=labelKn,conf=conf,serverTrackId=srvId,description=desc,
                        symType="circular_arrow",arcPoints=arcPts,ahTip=ahTip,ahLeft=ahL,ahRight=ahR,
                        circCenterX=bCx,circCenterY=bCy,circRadius=bR,action=action,
                        arrowAnchorX=bCx,arrowAnchorY=bCy,arrowDirection="right",arrowSizePx=40f
                    });
                }
                else
                {
                    float x1=(float)d["bbox"][0],y1=(float)d["bbox"][1];
                    float x2=(float)d["bbox"][2],y2=(float)d["bbox"][3];
                    float ax=x2+20f, ay=(y1+y2)/2f; string adir="right"; float asz=40f;
                    if (d["arrow"]!=null)
                    {
                        if (d["arrow"]["anchor_x"] !=null) ax  =(float)d["arrow"]["anchor_x"];
                        if (d["arrow"]["anchor_y"] !=null) ay  =(float)d["arrow"]["anchor_y"];
                        if (d["arrow"]["direction"]!=null) adir=(string)d["arrow"]["direction"];
                        if (d["arrow"]["size"]     !=null) asz =(float)d["arrow"]["size"];
                    }
                    dets.Add(new Det {
                        x1=x1,y1=y1,x2=x2,y2=y2,
                        label=label,labelKannada=labelKn,conf=conf,serverTrackId=srvId,description=desc,
                        symType="arrow",arrowAnchorX=ax,arrowAnchorY=ay,arrowDirection=adir,arrowSizePx=asz
                    });
                }
            }
            UpdateAdaptiveZoom(dets);
            if (dets.Count==0) return;
            dets = RunNMS(dets, nmsIoU);
            MatchDetectionsToTracks(dets);
        }
        catch (Exception ex) { Debug.LogWarning("[XRA] JSON: "+ex.Message); UpdateAdaptiveZoom(null); }
    }

    // ════════════════════════════════════════════════════════
    //  ADAPTIVE ZOOM
    // ════════════════════════════════════════════════════════
    void UpdateAdaptiveZoom(List<Det> dets)
    {
        if (!enableAdaptiveZoom || _streamer==null) return;
        bool good = dets!=null && dets.Count>0;
        if (good){_consecutiveGoodFrames++;_consecutiveBadFrames=0;}
        else     {_consecutiveBadFrames++;_consecutiveGoodFrames=0;}
        var target = _currentZoom;
        if (!good)
        {
            if (_currentZoom==QuestPassthroughStreamer.ZoomLevel.Zoom1x   && _consecutiveBadFrames>=badFramesTo1_5x)
                target=QuestPassthroughStreamer.ZoomLevel.Zoom1_5x;
            else if (_currentZoom==QuestPassthroughStreamer.ZoomLevel.Zoom1_5x && _consecutiveBadFrames>=badFramesTo2x)
                target=QuestPassthroughStreamer.ZoomLevel.Zoom2x;
        }
        else if (_currentZoom!=QuestPassthroughStreamer.ZoomLevel.Zoom1x && _consecutiveGoodFrames>=goodFramesTo1x)
            target=QuestPassthroughStreamer.ZoomLevel.Zoom1x;
        if (target!=_currentZoom)
        {
            _currentZoom=target; _consecutiveBadFrames=_consecutiveGoodFrames=0;
            _streamer.SetZoomLevel(_currentZoom);
        }
    }

    List<Det> RunNMS(List<Det> dets, float thr)
    {
        var sorted=dets.OrderByDescending(d=>d.conf).ToList(); var keep=new List<Det>();
        while (sorted.Count>0)
        {
            var cur=sorted[0]; keep.Add(cur); sorted.RemoveAt(0);
            for (int i=sorted.Count-1;i>=0;i--)
                if (CalcIoU(cur,sorted[i])>thr) sorted.RemoveAt(i);
        }
        return keep;
    }

    float CalcIoU(Det a, Det b)
    {
        float ix1=Mathf.Max(a.x1,b.x1),iy1=Mathf.Max(a.y1,b.y1);
        float ix2=Mathf.Min(a.x2,b.x2),iy2=Mathf.Min(a.y2,b.y2);
        float inter=Mathf.Max(0,ix2-ix1)*Mathf.Max(0,iy2-iy1);
        float union=(a.x2-a.x1)*(a.y2-a.y1)+(b.x2-b.x1)*(b.y2-b.y1)-inter;
        return union>0?inter/union:0;
    }

    // ════════════════════════════════════════════════════════
    //  TRACK MANAGEMENT
    // ════════════════════════════════════════════════════════
    void MatchDetectionsToTracks(List<Det> dets)
    {
        foreach (var t in _tracks.Values) t.seenThisFrame=false;
        foreach (var det in dets)
        {
            if (det.serverTrackId<0) continue;
            string key=$"srv_{det.serverTrackId}";
            if (_serverKeyToTrackId.TryGetValue(key,out int eid))
            {
                if (_tracks.ContainsKey(eid)){UpdateTrackFromDet(_tracks[eid],det);continue;}
                else _serverKeyToTrackId.Remove(key);
            }
        }
        foreach (var det in dets)
        {
            if (det.serverTrackId>=0 && _serverKeyToTrackId.ContainsKey($"srv_{det.serverTrackId}")) continue;
            int bestId=FindBestMatch(det);
            if (bestId!=-1){ UpdateTrackFromDet(_tracks[bestId],det);
                if (det.serverTrackId>=0) _serverKeyToTrackId[$"srv_{det.serverTrackId}"]=bestId; }
            else CreateTrack(det);
        }
    }

    int FindBestMatch(Det det)
    {
        int best=-1; float bs=0f;
        float dcx=(det.x1+det.x2)/2f, dcy=(det.y1+det.y2)/2f;
        foreach (var kv in _tracks)
        {
            var t=kv.Value;
            if (t.label!=det.label||t.seenThisFrame) continue;
            if (t.latestDet!=null){float iou=CalcIoU(det,t.latestDet);if(iou>matchIoUThreshold&&iou>bs){bs=iou;best=t.id;}}
            if (best==-1&&t.visuals!=null)
            {
                Vector3 sp=_mainCam.WorldToScreenPoint(t.smoothedWorldPos);
                if (sp.z>0&&Vector2.Distance(new Vector2(sp.x,sp.y),new Vector2(dcx,dcy))<matchPixelDistance){best=t.id;break;}
            }
        }
        return best;
    }

    void CreateTrack(Det det)
    {
        int id=_nextTrackId++;
        float pcx=(det.x1+det.x2)/2f, pcy=(det.y1+det.y2)/2f;
        Vector3 wp=PixelToWorld(pcx,pcy,out float depth);
        float ww=Mathf.Max((det.x2-det.x1)/fx*depth,minWorldSize);
        float wh=Mathf.Max((det.y2-det.y1)/fy*depth,minWorldSize);
        var t=new Track{id=id,label=det.label,labelKannada=det.labelKannada,latestDet=det,seenCount=1,
            lastSeenFrame=_frameCounter,lastSeenTime=Time.time,targetWorldPos=wp,targetWorldW=ww,targetWorldH=wh,
            smoothedWorldPos=wp,smoothedWorldW=ww,smoothedWorldH=wh,seenThisFrame=true,
            serverTrackId=det.serverTrackId,description=det.description};
        _tracks[id]=t;
        if (det.serverTrackId>=0) _serverKeyToTrackId[$"srv_{det.serverTrackId}"]=id;
    }

    void UpdateTrackFromDet(Track t, Det det)
    {
        t.latestDet=det;t.label=det.label;t.labelKannada=det.labelKannada;
        t.seenCount++;t.lastSeenFrame=_frameCounter;t.lastSeenTime=Time.time;
        t.seenThisFrame=true;t.serverTrackId=det.serverTrackId;t.description=det.description;
        float pcx=(det.x1+det.x2)/2f,pcy=(det.y1+det.y2)/2f;
        Vector3 wp=PixelToWorld(pcx,pcy,out float depth);
        t.targetWorldPos=wp;
        t.targetWorldW=Mathf.Max((det.x2-det.x1)/fx*depth,minWorldSize);
        t.targetWorldH=Mathf.Max((det.y2-det.y1)/fy*depth,minWorldSize);
    }

    Vector3 PixelToWorld(float px, float py, out float depth)
    {
        if (_mainCam==null){depth=fallbackDepth;return Vector3.zero;}
        float nx=(px-cx)/fx, ny=(py-cy)/fy;
        Vector3 ray=_mainCam.transform.rotation*new Vector3(nx,-ny,1f).normalized;
        if (debugDrawRays) Debug.DrawRay(_mainCam.transform.position,ray*5f,Color.cyan,0.1f);
        if (Physics.Raycast(_mainCam.transform.position,ray,out RaycastHit hit,20f)){depth=hit.distance;return hit.point;}
        depth=fallbackDepth; return _mainCam.transform.position+ray*fallbackDepth;
    }

    string GetDisplayLabel(Track t)
    {
        if (showBothLanguages) return $"<size=80%>{t.label}</size>\n<size=80%>{t.labelKannada}</size>";
        if (showKannada)       return t.labelKannada;
        if (showEnglish)       return t.label;
        return $"<size=80%>{t.label}</size>\n<size=80%>{t.labelKannada}</size>";
    }

    // ════════════════════════════════════════════════════════
    //  CREATE VISUALS
    // ════════════════════════════════════════════════════════
    void CreateVisualsForTrack(Track track)
    {
        VisualObject vo=GetVisualFromPool(); if (vo==null) return;
        ClassSweepConfig cfg=GetSweepConfig(track.label);

        if (cfg!=null)
        {
            if (vo.arrowGameObject!=null) vo.arrowGameObject.SetActive(false);
            SetupLR(vo.sweepArcLine, sweepColor, sweepLineWidth);
            if (showGhostArc) SetupLR(vo.ghostArcLine, ghostArcColor, sweepLineWidth*0.5f);
            else if (vo.ghostArcLine!=null) vo.ghostArcLine.gameObject.SetActive(false);
            if (vo.sweepArrowHeadGO!=null){vo.sweepArrowHeadGO.SetActive(true);BuildTriMesh(vo.sweepArrowHeadFilter,sweepColor);}
            vo.sweepT=0f; vo.sweepPausing=false; vo.sweepPauseT=0f;
        }
        else
        {
            if (vo.arrowGameObject!=null){vo.arrowGameObject.SetActive(true);BuildArrowMesh(vo.arrowMeshFilter,boxColor);}
            if (vo.sweepArcLine!=null)   vo.sweepArcLine.gameObject.SetActive(false);
            if (vo.ghostArcLine!=null)   vo.ghostArcLine.gameObject.SetActive(false);
            if (vo.sweepArrowHeadGO!=null) vo.sweepArrowHeadGO.SetActive(false);
        }

        if (vo.textMeshPro!=null)
        {
            if (kannadaFont!=null&&(showKannada||showBothLanguages)) vo.textMeshPro.font=kannadaFont;
            vo.textMeshPro.text=$"{GetDisplayLabel(track)} ({track.latestDet.conf:F2})";
            vo.textMeshPro.color=labelColor; vo.textMeshPro.alignment=TextAlignmentOptions.Center;
            vo.textMeshPro.fontSize=32; vo.textMeshPro.enableAutoSizing=false;
            vo.textMeshPro.richText=showBothLanguages; vo.textMeshPro.gameObject.SetActive(true);
        }
        if (!string.IsNullOrEmpty(track.description)) CreateDescriptionVisuals(vo,track);
        track.visuals=vo; vo.track=track; _activeVisuals.Add(vo);
    }

    void SetupLR(LineRenderer lr, Color col, float w)
    {
        if (lr==null) return;
        lr.gameObject.SetActive(true);
        lr.startColor=lr.endColor=col; lr.widthMultiplier=w;
        lr.useWorldSpace=true; lr.numCapVertices=8; lr.positionCount=2;
        var mat=new Material(Shader.Find("Sprites/Default")); mat.color=col; lr.material=mat;
    }

    // ════════════════════════════════════════════════════════
    //  UPDATE VISUALS   ← MAIN RENDER LOOP
    // ════════════════════════════════════════════════════════
    void UpdateVisualFromTrack(Track track)
    {
        if (track.visuals==null||_mainCam==null) return;

        Vector3 camPos  =_mainCam.transform.position;
        Vector3 camFwd  =_mainCam.transform.forward;
        Vector3 camUp   =_mainCam.transform.up;
        Vector3 camRight=_mainCam.transform.right;
        Vector3 center  =track.smoothedWorldPos;
        float   width   =track.smoothedWorldW;
        float   height  =track.smoothedWorldH;
        float   dist    =Vector3.Distance(camPos,center);
        Det     det     =track.latestDet;

        ClassSweepConfig cfg=GetSweepConfig(track.label);

        if (cfg!=null)
        {
            // ────────────────────────────────────────────────
            //  ANIMATED SWEEP ARROW
            //
            //  HOW THE PLANE WORKS:
            //
            //  HORIZONTAL (machine/valve):
            //    axisA = camera-right flattened to world XZ plane
            //    axisB = camera-forward flattened to world XZ plane
            //    → the arc lies on the floor/table, seen from above
            //    → turns like a steering wheel / valve handle
            //    → START at Right (3-o'clock in that flat plane)
            //    → sweeps CW: handle moves from right → forward → left
            //
            //  VERTICAL (roller, roll, key):
            //    axisA = camRight  (horizontal in camera view)
            //    axisB = camUp     (vertical   in camera view)
            //    → the arc faces the camera like a spinning wheel
            //
            //    roller/roll: start RIGHT (3-o'clock), sweep CW
            //      → tip moves right → down → left  (surface rolling right)
            //
            //    key: start BOTTOM (6-o'clock = 270°), sweep CCW
            //      → tip moves from bottom upward 180° to top
            // ────────────────────────────────────────────────

            var vo=track.visuals;

            // Advance animation
            if (vo.sweepPausing)
            {
                vo.sweepPauseT+=Time.deltaTime;
                if (vo.sweepPauseT>=sweepPauseSec){vo.sweepPausing=false;vo.sweepPauseT=0f;vo.sweepT=0f;}
            }
            else
            {
                vo.sweepT+=Time.deltaTime/sweepCycleSec;
                if (vo.sweepT>=1f){vo.sweepT=1f;vo.sweepPausing=true;}
            }

            // Radius
            float radius=Mathf.Clamp(Mathf.Max(width,height)*sweepRadiusFactor,0.05f,0.5f);

            // ── Build arc plane basis vectors ────────────────
            Vector3 axisA, axisB;
            if (cfg.plane==SweepPlane.Horizontal)
            {
                // Flatten camRight to XZ → "right" on the floor
                axisA=new Vector3(camRight.x,0,camRight.z).normalized;
                if (axisA.sqrMagnitude<0.01f) axisA=Vector3.right;
                // Flatten camFwd to XZ → "forward" on the floor
                axisB=new Vector3(camFwd.x,0,camFwd.z).normalized;
                if (axisB.sqrMagnitude<0.01f) axisB=Vector3.forward;
            }
            else // Vertical: arc faces the camera
            {
                axisA=camRight;   // → screen-right
                axisB=camUp;      // → screen-up
            }

            // ── Start angle (degrees, standard math coords) ──
            //   Right  →   0° (3-o'clock)
            //   Bottom → 270° (6-o'clock)
            float startDeg = cfg.startDir==SweepStartDir.Right ? 0f : 270f;

            // CW = decreasing angle in standard math convention
            float sign = cfg.clockwise ? -1f : 1f;

            // Current animated sweep
            float curSweep = cfg.sweepDeg * vo.sweepT;
            int   numPts   = Mathf.Max(2, Mathf.CeilToInt(sweepSegments * vo.sweepT));

            // Ghost arc (full sweep, faded)
            if (showGhostArc && vo.ghostArcLine!=null && vo.ghostArcLine.gameObject.activeSelf)
            {
                int gPts=sweepSegments+1;
                vo.ghostArcLine.positionCount=gPts;
                for (int i=0;i<gPts;i++)
                {
                    float frac=(float)i/(gPts-1);
                    vo.ghostArcLine.SetPosition(i,
                        ArcPt(center,axisA,axisB,radius, startDeg+sign*cfg.sweepDeg*frac));
                }
                vo.ghostArcLine.widthMultiplier=sweepLineWidth*0.5f*Mathf.Clamp(dist*0.5f,0.5f,3f);
            }

            // Animated arc
            if (vo.sweepArcLine!=null && numPts>=2)
            {
                vo.sweepArcLine.positionCount=numPts;
                for (int i=0;i<numPts;i++)
                {
                    float frac=(float)i/(numPts-1);
                    vo.sweepArcLine.SetPosition(i,
                        ArcPt(center,axisA,axisB,radius, startDeg+sign*curSweep*frac));
                }
                vo.sweepArcLine.widthMultiplier=sweepLineWidth*Mathf.Clamp(dist*0.5f,0.5f,3f);
            }

            // Arrowhead at live tip
            if (vo.sweepArrowHeadGO!=null)
            {
                float   tipDeg  =startDeg+sign*curSweep;
                Vector3 tipPos  =ArcPt(center,axisA,axisB,radius,tipDeg);
                Vector3 tangent =ArcTan(axisA,axisB,tipDeg+sign*90f);

                vo.sweepArrowHeadGO.transform.position=tipPos;
                if (tangent.sqrMagnitude>0.001f)
                {
                    // For horizontal arc: face up so triangle is visible from above
                    // For vertical arc  : face toward camera
                    Vector3 faceNormal = cfg.plane==SweepPlane.Horizontal ? Vector3.up : -camFwd;
                    vo.sweepArrowHeadGO.transform.rotation=Quaternion.LookRotation(faceNormal, tangent);
                }
                float ahSz=sweepArrowHeadSize*Mathf.Clamp(dist*0.5f,0.5f,3f);
                vo.sweepArrowHeadGO.transform.localScale=Vector3.one*Mathf.Max(ahSz,0.008f);
            }

            // Label
            if (vo.textMeshPro!=null)
            {
                vo.textMeshPro.text=
                    $"{GetDisplayLabel(track)}\n" +
                    $"<size=85%>{ActionLabel(cfg,det)}</size>\n" +
                    $"<size=60%>conf:{(det!=null?det.conf:0f):F2}</size>";

                Vector3 lblPos = cfg.plane==SweepPlane.Horizontal
                    ? center + Vector3.up*(radius+labelYOffset*1.5f)
                    : center + camUp    *(radius+labelYOffset*1.5f);

                vo.textMeshPro.transform.position=lblPos;
                vo.textMeshPro.transform.rotation=Quaternion.LookRotation(lblPos-camPos);
                float ts=Mathf.Clamp(dist*textSize*0.01f,0.01f,0.12f);
                vo.textMeshPro.transform.localScale=Vector3.one*ts;
                if (kannadaFont!=null&&(showKannada||showBothLanguages)) vo.textMeshPro.font=kannadaFont;
                vo.textMeshPro.richText=true;
                vo.textMeshPro.gameObject.SetActive(true);
            }
        }
        else
        {
            // ── Standard directional arrow ───────────────────
            Vector3 anchor;
            if (det!=null&&det.arrowAnchorX>0f)
                anchor=PixelToWorld(det.arrowAnchorX,det.arrowAnchorY,out float _);
            else
                anchor=center+camRight*(width*0.5f+arrowOffsetRight);

            string dir=det!=null?det.arrowDirection:"right";
            Vector3 arDir=dir switch{"left"=>-camRight,"up"=>camUp,"down"=>-camUp,_=>camRight};
            float sLen=arrowWorldLength*Mathf.Clamp(dist*0.5f,0.5f,3f);

            if (track.visuals.arrowGameObject!=null)
            {
                track.visuals.arrowGameObject.transform.position=anchor;
                float ang=Mathf.Atan2(Vector3.Dot(arDir,camUp),Vector3.Dot(arDir,camRight))*Mathf.Rad2Deg;
                track.visuals.arrowGameObject.transform.rotation=
                    Quaternion.LookRotation(-camFwd,camUp)*Quaternion.Euler(0,0,ang);
                track.visuals.arrowGameObject.transform.localScale=Vector3.one*sLen;
            }
            if (track.visuals.textMeshPro!=null&&det!=null)
            {
                Vector3 tipPos=anchor+arDir*sLen*1.15f;
                track.visuals.textMeshPro.transform.position=tipPos+camUp*labelYOffset;
                track.visuals.textMeshPro.transform.rotation=
                    Quaternion.LookRotation(track.visuals.textMeshPro.transform.position-camPos);
                track.visuals.textMeshPro.text=$"{GetDisplayLabel(track)} ({det.conf:F2})";
                float ts=Mathf.Clamp(dist*textSize*0.01f,0.01f,0.1f);
                track.visuals.textMeshPro.transform.localScale=Vector3.one*ts;
                if (kannadaFont!=null&&(showKannada||showBothLanguages)) track.visuals.textMeshPro.font=kannadaFont;
                track.visuals.textMeshPro.richText=showBothLanguages;
                track.visuals.textMeshPro.gameObject.SetActive(true);
            }
        }

        // Description panel
        if (track.visuals.descriptionText!=null&&!string.IsNullOrEmpty(track.description))
        {
            Vector3 dPos=center-camUp*(height*0.5f+descriptionYOffset);
            track.visuals.descriptionContainer.transform.position=dPos;
            track.visuals.descriptionContainer.transform.rotation=Quaternion.LookRotation(dPos-camPos);
            track.visuals.descriptionText.text=track.description;
            float ds=Mathf.Clamp(dist*descriptionTextSize*0.01f,0.005f,0.05f);
            track.visuals.descriptionContainer.transform.localScale=Vector3.one*ds;
            track.visuals.descriptionText.ForceMeshUpdate();
            Bounds tb=track.visuals.descriptionText.textBounds;
            if (track.visuals.descriptionBg!=null)
            {
                Vector3 bgS=tb.size*(1f+descriptionBgPadding);
                bgS.x=Mathf.Max(0.01f,bgS.x);bgS.y=Mathf.Max(0.01f,bgS.y);bgS.z=1f;
                track.visuals.descriptionBg.transform.localScale=bgS;
            }
        }
        track.visuals.gameObject.transform.position=center;
    }

    // ── arc math ─────────────────────────────────────────────
    static Vector3 ArcPt(Vector3 c, Vector3 aA, Vector3 aB, float r, float deg)
    {
        float rad=deg*Mathf.Deg2Rad;
        return c+(aA*Mathf.Cos(rad)+aB*Mathf.Sin(rad))*r;
    }
    static Vector3 ArcTan(Vector3 aA, Vector3 aB, float deg)
    {
        float rad=deg*Mathf.Deg2Rad;
        return (-aA*Mathf.Sin(rad)+aB*Mathf.Cos(rad)).normalized;
    }

    // ── action label ─────────────────────────────────────────
    string ActionLabel(ClassSweepConfig cfg, Det det)
    {
        string sym=cfg.clockwise?"↻":"↺";
        switch (cfg.className.ToLower())
        {
            case "machine": return $"{sym} Turn RIGHT → ON  |  {cfg.sweepDeg}°  [Horizontal]";
            case "roller":
            case "roll":    return $"{sym} Rotate RIGHT  |  {cfg.sweepDeg}°  [Vertical]";
            case "key":     return $"↑ Push key UP  |  {cfg.sweepDeg}°  [Vertical]";
            default:
                string a=det?.action??""; if (a=="turn_on") a="Turn ON";
                return $"{sym} {a}  {cfg.sweepDeg}°";
        }
    }

    // ════════════════════════════════════════════════════════
    //  MESH BUILDERS
    // ════════════════════════════════════════════════════════
    void BuildArrowMesh(MeshFilter mf, Color col)
    {
        if (mf==null) return;
        Mesh m=new Mesh{name="ArrowMesh"};
        float len=1f,hl=len*arrowHeadRatio,sl=len-hl;
        float sw=arrowWorldWidth/arrowWorldLength,hw=sw*3.5f;
        m.vertices=new Vector3[]{
            new Vector3(0,-sw*.5f,0),new Vector3(0,sw*.5f,0),
            new Vector3(sl,sw*.5f,0),new Vector3(sl,-sw*.5f,0),
            new Vector3(sl,-hw*.5f,0),new Vector3(sl,hw*.5f,0),
            new Vector3(len,0,0)};
        m.triangles=new int[]{0,1,2,0,2,3,4,5,6};
        m.RecalculateNormals(); mf.mesh=m;
        var mr=mf.GetComponent<MeshRenderer>();
        if (mr){var mat=new Material(Shader.Find("Sprites/Default"));mat.color=col;mr.material=mat;}
    }

    void BuildTriMesh(MeshFilter mf, Color col)
    {
        if (mf==null) return;
        Mesh m=new Mesh{name="SweepHead"};
        m.vertices=new Vector3[]{
            new Vector3( 0f, 0.5f,0),   // tip
            new Vector3(-0.4f,-0.5f,0), // left base
            new Vector3( 0.4f,-0.5f,0)  // right base
        };
        m.triangles=new int[]{0,1,2};
        m.RecalculateNormals(); mf.mesh=m;
        var mr=mf.GetComponent<MeshRenderer>();
        if (mr){var mat=new Material(Shader.Find("Sprites/Default"));mat.color=col;mr.material=mat;}
    }

    void CreateDescriptionVisuals(VisualObject v, Track t)
    {
        GameObject dc=new GameObject("DescContainer");
        dc.transform.SetParent(v.gameObject.transform,false);
        TextMeshPro dt=dc.AddComponent<TextMeshPro>();
        dt.text=t.description;dt.color=descriptionTextColor;
        dt.alignment=TextAlignmentOptions.Center;dt.fontSize=24;
        dt.enableAutoSizing=false;dt.richText=false;
        if (kannadaFont!=null) dt.font=kannadaFont;
        GameObject bg=GameObject.CreatePrimitive(PrimitiveType.Quad);
        bg.name="DescBg";bg.transform.SetParent(dc.transform,false);
        bg.transform.localPosition=new Vector3(0,0,-0.01f);
        var bm=new Material(Shader.Find("Sprites/Default"));bm.color=descriptionBgColor;
        bg.GetComponent<MeshRenderer>().material=bm;
        v.descriptionContainer=dc;v.descriptionText=dt;v.descriptionBg=bg;
    }

    // ════════════════════════════════════════════════════════
    //  VISUAL POOL
    // ════════════════════════════════════════════════════════
    VisualObject GetVisualFromPool()
    {
        foreach (var pv in _visualPool)
        {
            if (!pv.gameObject.activeSelf)
            {
                pv.gameObject.SetActive(true);
                if (pv.textMeshPro!=null)
                {
                    if (kannadaFont!=null&&(showKannada||showBothLanguages)) pv.textMeshPro.font=kannadaFont;
                    pv.textMeshPro.richText=showBothLanguages;
                    pv.textMeshPro.gameObject.SetActive(true);
                }
                pv.sweepT=0f;pv.sweepPausing=false;pv.sweepPauseT=0f;
                return pv;
            }
        }
        GameObject root=new GameObject("TrackVisual"); root.transform.SetParent(transform);

        GameObject arrowGO=new GameObject("Arrow"); arrowGO.transform.SetParent(root.transform,false);
        arrowGO.AddComponent<MeshFilter>(); arrowGO.AddComponent<MeshRenderer>();

        GameObject sweepGO=new GameObject("SweepArc"); sweepGO.transform.SetParent(root.transform,false);
        LineRenderer sweepLR=sweepGO.AddComponent<LineRenderer>();
        sweepLR.useWorldSpace=true;sweepLR.loop=false;sweepLR.positionCount=2;sweepLR.numCapVertices=8;
        sweepGO.SetActive(false);

        GameObject ghostGO=new GameObject("GhostArc"); ghostGO.transform.SetParent(root.transform,false);
        LineRenderer ghostLR=ghostGO.AddComponent<LineRenderer>();
        ghostLR.useWorldSpace=true;ghostLR.loop=false;ghostLR.positionCount=2;ghostLR.numCapVertices=8;
        ghostGO.SetActive(false);

        GameObject ahGO=new GameObject("SweepHead"); ahGO.transform.SetParent(root.transform,false);
        MeshFilter ahMf=ahGO.AddComponent<MeshFilter>(); ahGO.AddComponent<MeshRenderer>();
        ahGO.SetActive(false);

        GameObject lblGO=new GameObject("Label"); lblGO.transform.SetParent(root.transform);
        TextMeshPro tmp=lblGO.AddComponent<TextMeshPro>();
        tmp.alignment=TextAlignmentOptions.Center;tmp.fontSize=32;
        tmp.color=labelColor;tmp.enableAutoSizing=false;tmp.richText=showBothLanguages;
        if (kannadaFont!=null&&(showKannada||showBothLanguages)) tmp.font=kannadaFont;

        var nv=new VisualObject{gameObject=root,arrowGameObject=arrowGO,
            arrowMeshFilter=arrowGO.GetComponent<MeshFilter>(),
            sweepArcLine=sweepLR,ghostArcLine=ghostLR,
            sweepArrowHeadGO=ahGO,sweepArrowHeadFilter=ahMf,textMeshPro=tmp};
        _visualPool.Add(nv);
        return nv;
    }

    void ReturnVisualToPool(VisualObject v)
    {
        if (v==null) return;
        if (v.descriptionContainer!=null)
        {Destroy(v.descriptionContainer);v.descriptionContainer=null;v.descriptionText=null;v.descriptionBg=null;}
        v.gameObject.SetActive(false);
        if (_activeVisuals.Contains(v)) _activeVisuals.Remove(v);
    }

    // ════════════════════════════════════════════════════════
    //  EXPIRE / LANGUAGE
    // ════════════════════════════════════════════════════════
    void ExpireTracksByTime()
    {
        var rem=new List<int>(); float now=Time.time;
        foreach (var kv in _tracks)
            if ((_frameCounter-kv.Value.lastSeenFrame)>framesToExpire||(now-kv.Value.lastSeenTime)>expireSeconds)
                rem.Add(kv.Key);
        foreach (int id in rem)
        {
            if (!_tracks.ContainsKey(id)) continue;
            if (_tracks[id].visuals!=null) ReturnVisualToPool(_tracks[id].visuals);
            var keys=_serverKeyToTrackId.Where(kv=>kv.Value==id).Select(kv=>kv.Key).ToList();
            foreach (var k in keys) _serverKeyToTrackId.Remove(k);
            _tracks.Remove(id);
        }
    }

    void UpdateLanguageSettings()
    {
        foreach (var v in _activeVisuals)
            if (v.textMeshPro!=null&&v.track!=null)
            {
                v.textMeshPro.text=$"{GetDisplayLabel(v.track)} ({v.track.latestDet.conf:F2})";
                if (kannadaFont!=null&&(showKannada||showBothLanguages)) v.textMeshPro.font=kannadaFont;
                v.textMeshPro.richText=showBothLanguages;
            }
    }

    void OnDestroy()
    {
        try{_stream?.Close();}catch{}try{_client?.Close();}catch{}try{_listener?.Stop();}catch{}
        foreach (var v in _visualPool) if (v.gameObject!=null) Destroy(v.gameObject);
        _tracks.Clear();_serverKeyToTrackId.Clear();_visualPool.Clear();_activeVisuals.Clear();
    }

    // ════════════════════════════════════════════════════════
    //  DATA CLASSES
    // ════════════════════════════════════════════════════════
    class Det
    {
        public float x1,y1,x2,y2,conf,arrowAnchorX,arrowAnchorY,arrowSizePx=40f;
        public string label,labelKannada,description,arrowDirection="right",symType="arrow",action="";
        public int serverTrackId=-1;
        public List<Vector2> arcPoints=null;
        public Vector2 ahTip,ahLeft,ahRight;
        public float circCenterX,circCenterY,circRadius;
    }

    class Track
    {
        public int id,seenCount,lastSeenFrame,serverTrackId=-1;
        public string label,labelKannada,description;
        public Det latestDet;
        public float lastSeenTime;
        public bool seenThisFrame;
        public Vector3 targetWorldPos,smoothedWorldPos;
        public float targetWorldW,targetWorldH,smoothedWorldW,smoothedWorldH;
        public VisualObject visuals;
    }

    class VisualObject
    {
        public GameObject  gameObject,arrowGameObject,sweepArrowHeadGO,descriptionContainer,descriptionBg;
        public MeshFilter  arrowMeshFilter,sweepArrowHeadFilter;
        public LineRenderer sweepArcLine,ghostArcLine;
        public TextMeshPro textMeshPro,descriptionText;
        public float sweepT=0f,sweepPauseT=0f;
        public bool  sweepPausing=false;
        public Track track;
    }
}

// ════════════════════════════════════════════════════════════
public class RotatingCube : MonoBehaviour
{
    public float rotationSpeed=45f;
    void Update()=>transform.Rotate(Vector3.up,rotationSpeed*Time.deltaTime,Space.World);
}
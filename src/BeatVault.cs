using System.Collections.Generic;
using UnityEngine;

// BEAT VAULT — a one-button rhythm RUNNER. A glowing runner auto-sprints down a neon lane while
// luminous HURDLE-NOTES flow toward you locked to a 120 BPM conductor. Your single job: TAP (space /
// click / any key / touch, anywhere on screen) to VAULT each hurdle exactly as it crosses the bright
// STRIKE RING at your feet. Perfect timing chains a rising pentatonic melody and a score multiplier;
// mistimed mashing WHIFFS (breaks the combo); a hurdle you fail to vault SLAMS the runner and drains
// health. Clean vaults build OVERDRIVE (fever) — the world rushes, the runner leaves a light trail,
// score doubles. Health hits zero => WIPEOUT -> tap to run again. Difficulty ramps endlessly (denser
// beats + eighth-note doubles).
//
// This is the studio's RUNNER take on rhythm-tap, deliberately distinct from its three note-at-a-line
// rhythm games (pulse-lanes 4-lane taps, drum-rush taiko, vector-beat directional flick): here the
// note-hit response drives a MOVING avatar over a hazard, so timing = vault, and clean vaults feed a
// speed/FOV momentum surge. Notes flow, you tap on the beat, but the fantasy is running a neon gauntlet.
//
// 100% code-generated for reliable WebGL with engine-code stripping disabled: NO Rigidbody / NO
// colliders anywhere. Everything is pure Transform + arithmetic timing judgment (a tap is scored by
// |tapTime - beatArrivalTime|, not physics). Notes/rungs/pylons are pooled or modulo-scrolled so GC is
// flat and fps holds at 60. The default scene camera/light are stripped and rebuilt so we never
// double-light. Juice supplies strip-safe FX/BGM.
public class BeatVault : MonoBehaviour
{
    [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.AfterSceneLoad)]
    static void Bootstrap()
    {
        Application.runInBackground = true;
        var go = new GameObject("__BeatVault");
        go.AddComponent<BeatVault>();
        DontDestroyOnLoad(go);
    }

    // ---- conductor / timing ----
    const float BPM = 120f;
    static readonly float BEAT = 60f / BPM;      // 0.5s
    const float LEAD = 2.6f;                     // grace before the first note arrives
    const float APPROACH_TIME = 2.0f;            // travel time from spawn to the strike line
    const float APPROACH_DIST = 26f;             // world distance travelled in that time
    static readonly float NOTE_SPEED = APPROACH_DIST / APPROACH_TIME;
    const float PERFECT_W = 0.11f;               // |dt| <= => PERFECT  (forgiving, casual-friendly)
    const float GOOD_W = 0.22f;                  // |dt| <= => GOOD (else whiff on a tap)
    const float MISS_LATE = 0.24f;               // note passes this far unstruck => MISS

    // ---- lane / avatar ----
    const float LANE_HW = 3.2f;                  // lane half-width
    const float STRIKE_Z = 0f;                   // runner + strike ring live here
    const float DESPAWN_Z = -6f;
    const float JUMP_DUR = 0.46f;
    const float JUMP_H = 2.35f;

    // ---- health / scoring ----
    const float HP_MAX = 100f;
    const float HP_MISS = 16f;
    const float HP_WHIFF = 2f;
    const int   FEVER_COMBO = 12;
    const float MAX_DT = 0.04f;
    const float FOV = 56f;

    static readonly float[] PENTA = { 523.25f, 587.33f, 659.25f, 783.99f, 880f, 1046.5f, 1174.66f, 1318.5f, 1568f };

    enum State { Play, Over }
    State state = State.Play;

    // ---------------------------------------------------------------- entities
    class Note
    {
        public bool active, judged, isDouble;
        public float arrival;            // songTime at which it crosses the strike line
        public Transform tr;             // root (moves in Z)
        public Transform bar, glow, ring;
        public Material barMat, glowMat, ringMat;
    }
    readonly List<Note> notes = new List<Note>();     // active notes
    readonly Stack<Note> pool = new Stack<Note>();

    // decorative scrollers (modulo, beat-aligned rungs + parallax pylons)
    Transform[] rungs; Material[] rungMats;
    Transform[] pylonsL, pylonsR; Material[] pylonMatL, pylonMatR;
    float rungSpan, pylonSpan;

    // ---------------------------------------------------------------- scene refs
    Transform cam; Camera camComp;
    Transform laneRoot;
    Transform runner, runnerBody, runnerHead, runnerGlow, strikeRing, strikeDisc;
    Material runnerBodyMat, runnerHeadMat, strikeRingMat, strikeDiscMat;
    Light sun;
    TextMesh hudScore, hudBest, hudAcc, comboText, judgeText, banner, hint, dbg;
    Transform hpBarBG, hpBarFill, feverTint;
    Material hpFillMat, feverTintMat;

    // ---------------------------------------------------------------- run state
    float songTime;
    int   nextBeat;                 // next beat index to schedule
    bool  lastWasDouble;
    int   score, best;
    int   comboC, comboMax;
    float mult = 1f;
    float hp = HP_MAX;
    int   pCount, gCount, mCount;   // perfect / good / miss tallies
    bool  fever; float feverAmt;
    float speedMul = 1f;            // visual momentum surge

    // runner animation
    float runBob, jumpT = 99f, runnerLean;

    // input
    bool attract = true;
    bool tapEdge;

    // camera / hud
    Vector3 camVel; float halfH = 6f, halfW = 9f, hudScale = 1f;
    bool showDbg; float fps; float bannerTimer, overTimer, judgeTimer;
    int lastJudge;                  // 0 none,1 perfect,2 good,3 miss,4 whiff
    System.Random rng = new System.Random(20260704);

    // ===================================================================== boot
    void Start()
    {
        foreach (var c in FindObjectsByType<Camera>(FindObjectsSortMode.None)) Destroy(c.gameObject);
        foreach (var l in FindObjectsByType<Light>(FindObjectsSortMode.None)) Destroy(l.gameObject);
        foreach (var mr in FindObjectsByType<MeshRenderer>(FindObjectsSortMode.None))
            if (mr.gameObject.name == "Cube" || mr.gameObject.name == "Sphere") Destroy(mr.gameObject);

        best = PlayerPrefs.GetInt("beatvault_best", 0);

        BuildEnvironment();
        BuildCamera();
        BuildSky();
        laneRoot = new GameObject("Lane").transform;
        BuildLane();
        BuildScrollers();
        BuildRunner();
        BuildHud();
        NewGame();
    }

    // ===================================================================== materials
    static Material Mat(Color c, float metallic, float smooth, float emi)
    {
        var sh = Shader.Find("Universal Render Pipeline/Lit");
        if (sh == null) sh = Shader.Find("Standard");
        var m = new Material(sh);
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        if (m.HasProperty("_Color")) m.SetColor("_Color", c);
        if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", metallic);
        if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", smooth);
        if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", smooth);
        if (emi > 0f && m.HasProperty("_EmissionColor"))
        {
            m.EnableKeyword("_EMISSION");
            m.SetColor("_EmissionColor", c * emi);
        }
        return m;
    }

    static Material MatUnlit(Color c)
    {
        var sh = Shader.Find("Sprites/Default");
        if (sh == null) sh = Shader.Find("Universal Render Pipeline/Lit");
        var m = new Material(sh) { color = c };
        if (m.HasProperty("_BaseColor")) m.SetColor("_BaseColor", c);
        return m;
    }

    static void NoCollide(GameObject g) { var c = g.GetComponent<Collider>(); if (c) Destroy(c); }

    // ===================================================================== environment
    void BuildEnvironment()
    {
        sun = new GameObject("Sun").AddComponent<Light>();
        sun.type = LightType.Directional;
        sun.color = new Color(0.9f, 0.95f, 1f);
        sun.intensity = 1.1f;
        sun.transform.rotation = Quaternion.Euler(48f, 12f, 0f);
        sun.shadows = LightShadows.None;

        RenderSettings.ambientMode = UnityEngine.Rendering.AmbientMode.Trilight;
        RenderSettings.ambientSkyColor     = new Color(0.26f, 0.34f, 0.58f);
        RenderSettings.ambientEquatorColor = new Color(0.15f, 0.18f, 0.34f);
        RenderSettings.ambientGroundColor  = new Color(0.03f, 0.04f, 0.09f);

        RenderSettings.fog = true;
        RenderSettings.fogMode = FogMode.Linear;
        RenderSettings.fogColor = new Color(0.05f, 0.06f, 0.13f);
        RenderSettings.fogStartDistance = 16f;
        RenderSettings.fogEndDistance = 46f;
    }

    void BuildCamera()
    {
        var cgo = new GameObject("MainCamera");
        cgo.tag = "MainCamera";
        camComp = cgo.AddComponent<Camera>();
        camComp.clearFlags = CameraClearFlags.SolidColor;
        camComp.backgroundColor = new Color(0.04f, 0.05f, 0.1f);
        camComp.fieldOfView = FOV;
        camComp.farClipPlane = 200f;
        cgo.AddComponent<AudioListener>();
        cam = cgo.transform;
        cam.position = new Vector3(0f, 4.4f, -7.4f);
        cam.LookAt(new Vector3(0f, 1.1f, 11f));
    }

    void BuildSky()
    {
        var q = GameObject.CreatePrimitive(PrimitiveType.Quad);
        NoCollide(q); q.name = "Sky";
        var m = MatUnlit(Color.white); m.mainTexture = MakeSkyTex();
        q.GetComponent<Renderer>().sharedMaterial = m;
        q.transform.SetParent(cam, false);
        q.transform.localPosition = new Vector3(0f, 0f, 150f);
        q.transform.localScale = new Vector3(460f, 300f, 1f);
    }

    static Texture2D MakeSkyTex()
    {
        int W = 64, Hh = 256;
        var t = new Texture2D(W, Hh, TextureFormat.RGBA32, false);
        var top = new Color(0.02f, 0.03f, 0.09f);
        var mid = new Color(0.07f, 0.06f, 0.20f);
        var hor = new Color(0.22f, 0.08f, 0.30f);
        for (int y = 0; y < Hh; y++)
        {
            float f = y / (float)(Hh - 1);
            Color c = f < 0.42f ? Color.Lerp(hor, mid, f / 0.42f) : Color.Lerp(mid, top, (f - 0.42f) / 0.58f);
            for (int x = 0; x < W; x++) t.SetPixel(x, y, c);
        }
        t.Apply(); t.wrapMode = TextureWrapMode.Clamp; t.filterMode = FilterMode.Bilinear;
        return t;
    }

    static Texture2D _discTex;
    static Texture2D DiscTex()
    {
        if (_discTex != null) return _discTex;
        int S = 96; var t = new Texture2D(S, S, TextureFormat.RGBA32, false);
        Vector2 c = new Vector2(S * 0.5f, S * 0.5f);
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), c) / (S * 0.5f);
                float a = Mathf.Clamp01(1f - d); a *= a;
                t.SetPixel(x, y, new Color(1f, 1f, 1f, a));
            }
        t.Apply(); t.wrapMode = TextureWrapMode.Clamp; t.filterMode = FilterMode.Bilinear;
        _discTex = t; return t;
    }

    static Texture2D _ringTex;
    static Texture2D RingTex()
    {
        if (_ringTex != null) return _ringTex;
        int S = 96; var t = new Texture2D(S, S, TextureFormat.RGBA32, false);
        Vector2 c = new Vector2(S * 0.5f, S * 0.5f);
        for (int y = 0; y < S; y++)
            for (int x = 0; x < S; x++)
            {
                float d = Vector2.Distance(new Vector2(x + 0.5f, y + 0.5f), c) / (S * 0.5f);
                float ring = Mathf.Exp(-((d - 0.80f) * (d - 0.80f)) / 0.010f);
                t.SetPixel(x, y, new Color(1f, 1f, 1f, Mathf.Clamp01(ring)));
            }
        t.Apply(); t.wrapMode = TextureWrapMode.Clamp; t.filterMode = FilterMode.Bilinear;
        _ringTex = t; return t;
    }

    // ===================================================================== lane
    void BuildLane()
    {
        var f = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(f);
        f.name = "LaneFloor";
        f.transform.SetParent(laneRoot, false);
        f.transform.localScale = new Vector3(LANE_HW * 2f, 0.5f, 220f);
        f.transform.localPosition = new Vector3(0f, -0.25f, 92f);
        f.GetComponent<Renderer>().sharedMaterial = Mat(new Color(0.07f, 0.10f, 0.19f), 0.15f, 0.45f, 0f);

        // glowing edge rails
        var railMat = Mat(new Color(0.2f, 0.6f, 1f), 0.3f, 0.7f, 1.4f);
        for (int s = -1; s <= 1; s += 2)
        {
            var r = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(r);
            r.transform.SetParent(laneRoot, false);
            r.transform.localScale = new Vector3(0.16f, 0.32f, 220f);
            r.transform.localPosition = new Vector3(s * LANE_HW, 0.05f, 92f);
            r.GetComponent<Renderer>().sharedMaterial = railMat;
        }

        // center guide line
        var g = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(g);
        g.transform.SetParent(laneRoot, false);
        g.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        g.transform.localPosition = new Vector3(0f, 0.011f, 92f);
        g.transform.localScale = new Vector3(0.08f, 220f, 1f);
        g.GetComponent<Renderer>().sharedMaterial = MatUnlit(new Color(0.3f, 0.5f, 0.8f, 0.35f));
    }

    void BuildScrollers()
    {
        // beat rungs: evenly spaced by (BEAT * NOTE_SPEED); modulo-scroll keeps them crossing z=0 on beats
        float gap = BEAT * NOTE_SPEED;
        int n = Mathf.CeilToInt((APPROACH_DIST + 6f) / gap) + 2;
        rungSpan = n * gap;
        rungs = new Transform[n]; rungMats = new Material[n];
        for (int i = 0; i < n; i++)
        {
            var q = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(q);
            q.name = "Rung";
            q.transform.SetParent(laneRoot, false);
            q.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
            q.transform.localScale = new Vector3(LANE_HW * 2f, 0.14f, 1f);
            rungMats[i] = MatUnlit(new Color(0.25f, 0.55f, 0.9f, 0.5f));
            q.GetComponent<Renderer>().sharedMaterial = rungMats[i];
            rungs[i] = q.transform;
        }

        // parallax pylons on both sides
        float pgap = 4.5f;
        int pn = Mathf.CeilToInt((APPROACH_DIST + 8f) / pgap) + 2;
        pylonSpan = pn * pgap;
        pylonsL = new Transform[pn]; pylonsR = new Transform[pn];
        pylonMatL = new Material[pn]; pylonMatR = new Material[pn];
        for (int i = 0; i < pn; i++)
        {
            pylonsL[i] = MakePylon(-1, out pylonMatL[i]);
            pylonsR[i] = MakePylon(1, out pylonMatR[i]);
        }
    }

    Transform MakePylon(int side, out Material mat)
    {
        var p = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(p);
        p.name = "Pylon";
        p.transform.SetParent(laneRoot, false);
        p.transform.localScale = new Vector3(0.22f, 2.6f, 0.22f);
        mat = Mat(new Color(0.9f, 0.3f, 0.8f), 0.3f, 0.6f, 1.6f);
        p.GetComponent<Renderer>().sharedMaterial = mat;
        return p.transform;
    }

    // ===================================================================== runner
    void BuildRunner()
    {
        runner = new GameObject("Runner").transform;
        runner.SetParent(laneRoot, false);
        runner.localPosition = new Vector3(0f, 0f, STRIKE_Z);

        var body = GameObject.CreatePrimitive(PrimitiveType.Capsule); NoCollide(body);
        body.transform.SetParent(runner, false);
        body.transform.localScale = new Vector3(0.7f, 0.62f, 0.7f);
        body.transform.localPosition = new Vector3(0f, 0.95f, 0f);
        runnerBodyMat = Mat(new Color(0.25f, 0.95f, 1f), 0.3f, 0.7f, 1.5f);
        body.GetComponent<Renderer>().sharedMaterial = runnerBodyMat;
        runnerBody = body.transform;

        var head = GameObject.CreatePrimitive(PrimitiveType.Sphere); NoCollide(head);
        head.transform.SetParent(runner, false);
        head.transform.localScale = Vector3.one * 0.5f;
        head.transform.localPosition = new Vector3(0f, 1.75f, 0f);
        runnerHeadMat = Mat(new Color(0.95f, 0.98f, 1f), 0.4f, 0.8f, 0.9f);
        head.GetComponent<Renderer>().sharedMaterial = runnerHeadMat;
        runnerHead = head.transform;

        // ground glow under runner
        var gl = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(gl);
        gl.transform.SetParent(runner, false);
        gl.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        gl.transform.localPosition = new Vector3(0f, 0.02f, 0f);
        gl.transform.localScale = Vector3.one * 2.4f;
        var glm = MatUnlit(new Color(0.3f, 0.9f, 1f, 0.6f)); glm.mainTexture = DiscTex();
        gl.GetComponent<Renderer>().sharedMaterial = glm;
        runnerGlow = gl.transform;

        // fixed strike ring at the line (the hit zone the notes converge onto)
        var sr = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(sr);
        sr.name = "StrikeRing";
        sr.transform.SetParent(laneRoot, false);
        sr.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        sr.transform.localPosition = new Vector3(0f, 0.03f, STRIKE_Z);
        sr.transform.localScale = new Vector3(LANE_HW * 2.05f, LANE_HW * 2.05f, 1f);
        strikeRingMat = MatUnlit(new Color(1f, 1f, 1f, 0.9f)); strikeRingMat.mainTexture = RingTex();
        sr.GetComponent<Renderer>().sharedMaterial = strikeRingMat;
        strikeRing = sr.transform;

        var sd = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(sd);
        sd.transform.SetParent(laneRoot, false);
        sd.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        sd.transform.localPosition = new Vector3(0f, 0.015f, STRIKE_Z);
        sd.transform.localScale = new Vector3(LANE_HW * 2f, LANE_HW * 2f, 1f);
        strikeDiscMat = MatUnlit(new Color(0.5f, 0.8f, 1f, 0.12f)); strikeDiscMat.mainTexture = DiscTex();
        sd.GetComponent<Renderer>().sharedMaterial = strikeDiscMat;
        strikeDisc = sd.transform;
    }

    // ===================================================================== notes (pooled)
    Note NewNoteObj()
    {
        var nt = new Note();
        var root = new GameObject("Note").transform;
        root.SetParent(laneRoot, false);
        nt.tr = root;

        var bar = GameObject.CreatePrimitive(PrimitiveType.Cube); NoCollide(bar);
        bar.transform.SetParent(root, false);
        bar.transform.localScale = new Vector3(LANE_HW * 1.85f, 0.55f, 0.4f);
        bar.transform.localPosition = new Vector3(0f, 0.55f, 0f);
        nt.barMat = Mat(new Color(1f, 0.3f, 0.6f), 0.3f, 0.6f, 1.6f);
        bar.GetComponent<Renderer>().sharedMaterial = nt.barMat;
        nt.bar = bar.transform;

        var glow = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(glow);
        glow.transform.SetParent(root, false);
        glow.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        glow.transform.localPosition = new Vector3(0f, 0.02f, 0f);
        glow.transform.localScale = new Vector3(LANE_HW * 2f, 1.6f, 1f);
        nt.glowMat = MatUnlit(new Color(1f, 0.4f, 0.7f, 0.55f)); nt.glowMat.mainTexture = DiscTex();
        glow.GetComponent<Renderer>().sharedMaterial = nt.glowMat;
        nt.glow = glow.transform;

        var ring = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(ring);
        ring.transform.SetParent(root, false);
        ring.transform.localRotation = Quaternion.Euler(90f, 0f, 0f);
        ring.transform.localPosition = new Vector3(0f, 0.04f, 0f);
        nt.ringMat = MatUnlit(new Color(1f, 0.9f, 0.95f, 0.85f)); nt.ringMat.mainTexture = RingTex();
        ring.GetComponent<Renderer>().sharedMaterial = nt.ringMat;
        nt.ring = ring.transform;

        return nt;
    }

    Note Spawn(float arrival, bool isDouble)
    {
        Note nt = pool.Count > 0 ? pool.Pop() : NewNoteObj();
        nt.active = true; nt.judged = false; nt.isDouble = isDouble; nt.arrival = arrival;
        Color c = isDouble ? new Color(1f, 0.72f, 0.2f) : new Color(1f, 0.3f, 0.6f);
        SetNoteColor(nt, c, 1.6f);
        nt.tr.gameObject.SetActive(true);
        float z = (arrival - songTime) * NOTE_SPEED;
        nt.tr.localPosition = new Vector3(0f, 0f, z);
        notes.Add(nt);
        return nt;
    }

    void SetNoteColor(Note nt, Color c, float emi)
    {
        if (nt.barMat.HasProperty("_BaseColor")) nt.barMat.SetColor("_BaseColor", c);
        if (nt.barMat.HasProperty("_Color")) nt.barMat.SetColor("_Color", c);
        if (nt.barMat.HasProperty("_EmissionColor")) { nt.barMat.EnableKeyword("_EMISSION"); nt.barMat.SetColor("_EmissionColor", c * emi); }
        nt.glowMat.color = new Color(c.r, c.g, c.b, 0.55f);
        nt.ringMat.color = new Color(1f, 1f, 1f, 0.85f);
    }

    void Recycle(Note nt)
    {
        nt.active = false;
        nt.tr.gameObject.SetActive(false);
        pool.Push(nt);
    }

    // ===================================================================== HUD
    void BuildHud()
    {
        hudScore = MakeText(TextAnchor.UpperLeft, 34, Color.white);
        hudBest  = MakeText(TextAnchor.UpperRight, 24, new Color(0.7f, 0.85f, 1f));
        hudAcc   = MakeText(TextAnchor.UpperRight, 22, new Color(0.6f, 0.95f, 0.85f));
        comboText = MakeText(TextAnchor.MiddleCenter, 40, new Color(0.5f, 0.95f, 1f));
        judgeText = MakeText(TextAnchor.MiddleCenter, 34, Color.white);
        judgeText.gameObject.SetActive(false);
        banner   = MakeText(TextAnchor.MiddleCenter, 46, Color.white);
        hint     = MakeText(TextAnchor.LowerCenter, 22, new Color(0.82f, 0.9f, 1f));
        dbg      = MakeText(TextAnchor.UpperLeft, 16, new Color(0.6f, 1f, 0.7f));
        dbg.gameObject.SetActive(false);

        hpBarBG = MakeQuad(new Color(0.1f, 0.12f, 0.2f, 0.85f));
        hpFillMat = MatUnlit(new Color(0.3f, 0.95f, 1f, 0.95f));
        var fill = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(fill);
        fill.name = "HpFill";
        fill.GetComponent<Renderer>().sharedMaterial = hpFillMat;
        fill.transform.SetParent(cam, false);
        hpBarFill = fill.transform;

        var ft = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(ft);
        ft.name = "FeverTint";
        feverTint = ft.transform;
        feverTint.SetParent(cam, false);
        feverTint.localPosition = new Vector3(0f, 0f, 6.2f);
        feverTint.localScale = new Vector3(44f, 28f, 1f);
        feverTintMat = MatUnlit(new Color(1f, 0.6f, 0.2f, 0f));
        ft.GetComponent<Renderer>().sharedMaterial = feverTintMat;
    }

    TextMesh MakeText(TextAnchor anchor, int size, Color col)
    {
        var go = new GameObject("T_" + anchor + "_" + size);
        go.transform.SetParent(cam, false);
        var tm = go.AddComponent<TextMesh>();
        tm.anchor = anchor; tm.alignment = TextAlignment.Center;
        tm.fontSize = size; tm.characterSize = 0.02f; tm.color = col;
        tm.font = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
        if (tm.font == null) tm.font = Resources.GetBuiltinResource<Font>("Arial.ttf");
        var mr = go.GetComponent<MeshRenderer>();
        mr.sharedMaterial = tm.font != null ? tm.font.material : mr.sharedMaterial;
        return tm;
    }

    Transform MakeQuad(Color c)
    {
        var q = GameObject.CreatePrimitive(PrimitiveType.Quad); NoCollide(q);
        q.GetComponent<Renderer>().sharedMaterial = MatUnlit(c);
        q.transform.SetParent(cam, false);
        return q.transform;
    }

    // ===================================================================== game flow
    void NewGame()
    {
        // clear notes
        for (int i = notes.Count - 1; i >= 0; i--) Recycle(notes[i]);
        notes.Clear();

        songTime = 0f; nextBeat = 0; lastWasDouble = false;
        score = 0; comboC = 0; comboMax = 0; mult = 1f;
        hp = HP_MAX; pCount = gCount = mCount = 0;
        fever = false; feverAmt = 0f; speedMul = 1f;
        jumpT = 99f; runnerLean = 0f;
        rng = new System.Random(9173 + TickSeed());
        state = State.Play;
        bannerTimer = 0f; overTimer = 0f; judgeTimer = 0f; lastJudge = 0;
    }

    int TickSeed()
    {
        return (score * 131 + Mathf.RoundToInt(Time.realtimeSinceStartup * 1000f)) & 0x7fffff;
    }

    int Level() { return 1 + Mathf.FloorToInt(songTime / 18f); }

    // schedule notes whose spawn window has arrived
    void ScheduleNotes()
    {
        // arrival time for a beat index
        while (true)
        {
            float arrival = LEAD + nextBeat * BEAT;
            if (songTime < arrival - APPROACH_TIME) break;   // not yet time to spawn this beat

            int lv = Level();
            float density = Mathf.Lerp(0.55f, 0.9f, Mathf.Clamp01((lv - 1) / 6f));
            bool place = rng.NextDouble() < density;
            // guarantee at least every other beat carries a note so the rhythm reads
            if (!place && (nextBeat % 2 == 0)) place = true;

            if (place)
            {
                Spawn(arrival, false);
                // eighth-note double: a quick second hurdle a half-beat later (harder levels)
                float doubleChance = Mathf.Clamp01((lv - 3) / 6f) * 0.35f;
                if (!lastWasDouble && lv >= 4 && rng.NextDouble() < doubleChance)
                {
                    Spawn(arrival + BEAT * 0.5f, true);
                    lastWasDouble = true;
                }
                else lastWasDouble = false;
            }
            nextBeat++;
        }
    }

    void Tap()
    {
        if (state != State.Play) return;

        // find nearest un-judged note by |arrival - songTime|
        Note best = null; float bestAbs = 999f;
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (!n.active || n.judged) continue;
            float adt = Mathf.Abs(n.arrival - songTime);
            if (adt < bestAbs) { bestAbs = adt; best = n; }
        }

        if (best != null && bestAbs <= GOOD_W)
        {
            bool perfect = bestAbs <= PERFECT_W;
            JudgeHit(best, perfect);
        }
        else
        {
            Whiff();
        }
    }

    void JudgeHit(Note n, bool perfect)
    {
        n.judged = true;
        comboC++; comboMax = Mathf.Max(comboMax, comboC);
        mult = Mathf.Clamp(1f + comboC * 0.15f, 1f, 9f);
        if (!fever && comboC >= FEVER_COMBO) fever = true;

        int baseScore = perfect ? 120 : 60;
        int gain = Mathf.RoundToInt(baseScore * mult) * (fever ? 2 : 1);
        score += gain;
        if (perfect) pCount++; else gCount++;
        hp = Mathf.Min(HP_MAX, hp + (perfect ? 1.6f : 0.6f));

        // rising pentatonic run keyed to combo
        int step = Mathf.Clamp((comboC - 1) % PENTA.Length, 0, PENTA.Length - 1);
        Juice.Blip(PENTA[step], perfect ? 0.09f : 0.08f, perfect ? 0.5f : 0.4f);

        // vault!
        jumpT = 0f;
        Vector3 fx = n.tr.position + Vector3.up * 0.6f;
        Juice.Pop(fx, perfect ? new Color(0.4f, 1f, 0.6f) : new Color(0.6f, 0.9f, 1f), perfect ? 10 : 7);
        SetNoteColor(n, perfect ? new Color(0.4f, 1f, 0.6f) : new Color(0.6f, 0.9f, 1f), 2.2f);
        if (perfect) Juice.Shake(0.12f);

        judgeText.text = perfect ? "PERFECT" : "GOOD";
        judgeText.color = perfect ? new Color(0.5f, 1f, 0.7f) : new Color(0.7f, 0.9f, 1f);
        judgeTimer = 0.42f; lastJudge = perfect ? 1 : 2;
    }

    void Whiff()
    {
        comboC = 0; mult = 1f; fever = false;
        hp = Mathf.Max(0f, hp - HP_WHIFF);
        Juice.Blip(120f, 0.09f, 0.35f);
        judgeText.text = "MISS!"; judgeText.color = new Color(1f, 0.55f, 0.4f);
        judgeTimer = 0.34f; lastJudge = 4;
        if (hp <= 0f) Die();
    }

    void MissNote(Note n)
    {
        n.judged = true;
        mCount++;
        comboC = 0; mult = 1f; fever = false;
        hp = Mathf.Max(0f, hp - HP_MISS);
        SetNoteColor(n, new Color(1f, 0.2f, 0.2f), 1.4f);
        Juice.Hit();
        Juice.Shake(0.3f);
        Juice.Pop(n.tr.position + Vector3.up * 0.6f, new Color(1f, 0.3f, 0.2f), 12);
        // runner stumble
        runnerLean = -0.5f;
        judgeText.text = "SLAM"; judgeText.color = new Color(1f, 0.4f, 0.3f);
        judgeTimer = 0.4f; lastJudge = 3;
        if (hp <= 0f) Die();
    }

    void Die()
    {
        if (state == State.Over) return;
        state = State.Over;
        overTimer = 0f;
        if (score > best) { best = score; PlayerPrefs.SetInt("beatvault_best", best); PlayerPrefs.Save(); }
        ShowBanner("WIPEOUT");
        Juice.Lose();
    }

    void ShowBanner(string s) { banner.text = s; bannerTimer = 1.1f; }

    // ===================================================================== update
    void Update()
    {
        float dt = Mathf.Min(Time.deltaTime, MAX_DT);
        fps = Mathf.Lerp(fps, 1f / Mathf.Max(1e-4f, Time.deltaTime), 0.1f);

        if (Input.GetKeyDown(KeyCode.F1)) { showDbg = !showDbg; dbg.gameObject.SetActive(showDbg); }

        ReadInput();

        if (state == State.Play)
        {
            songTime += dt;
            ScheduleNotes();
            if (attract) AutoPlay();
            if (tapEdge) Tap();
            AdvanceNotes(dt);
        }
        else if (state == State.Over)
        {
            overTimer += dt;
            if (attract && overTimer > 1.8f) NewGame();
        }

        tapEdge = false;
        UpdateVisualsAndHud(dt);
    }

    void ReadInput()
    {
        bool down = Input.GetKeyDown(KeyCode.Space) || Input.GetKeyDown(KeyCode.UpArrow) ||
                    Input.GetKeyDown(KeyCode.W) || Input.GetKeyDown(KeyCode.J) ||
                    Input.GetKeyDown(KeyCode.F) || Input.GetMouseButtonDown(0);
        // R (and Return) also restart from the game-over screen, as the banner advertises
        if (state == State.Over && (Input.GetKeyDown(KeyCode.R) || Input.GetKeyDown(KeyCode.Return)))
            down = true;
        // any touch
        if (Input.touchCount > 0)
            for (int i = 0; i < Input.touchCount; i++)
                if (Input.GetTouch(i).phase == TouchPhase.Began) down = true;

        if (down)
        {
            if (attract && state != State.Over) { attract = false; return; }  // first input just wakes it
            if (state == State.Over) { if (!attract) NewGame(); return; }
            tapEdge = true;
        }
    }

    // autopilot: tap each note dead-on at its arrival time
    void AutoPlay()
    {
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            if (!n.active || n.judged) continue;
            if (n.arrival - songTime <= 0.0f)   // it has reached (or is at) the strike line
            {
                JudgeHit(n, true);
                break;                          // one tap per frame, like a human
            }
        }
    }

    void AdvanceNotes(float dt)
    {
        for (int i = notes.Count - 1; i >= 0; i--)
        {
            var n = notes[i];
            float z = (n.arrival - songTime) * NOTE_SPEED;
            n.tr.localPosition = new Vector3(0f, 0f, z);

            if (!n.judged && songTime > n.arrival + MISS_LATE)
                MissNote(n);

            if (z < DESPAWN_Z)
            {
                notes.RemoveAt(i);
                Recycle(n);
            }
        }
    }

    // ===================================================================== visuals + hud
    void UpdateVisualsAndHud(float dt)
    {
        // fever / momentum
        feverAmt = Mathf.Lerp(feverAmt, fever ? 1f : 0f, dt * 4f);
        float targetSpeed = 1f + (fever ? 0.5f : 0f) + Mathf.Clamp01(comboC / 30f) * 0.35f;
        speedMul = Mathf.Lerp(speedMul, state == State.Play ? targetSpeed : 1f, dt * 3f);

        // runner run-cycle bob + jump arc + stumble lean recovery
        if (state == State.Play) runBob += dt * (8f + speedMul * 3f);
        float bob = Mathf.Abs(Mathf.Sin(runBob)) * 0.14f;
        float jy = 0f;
        if (jumpT < JUMP_DUR) { jumpT += dt; jy = Mathf.Sin(Mathf.PI * Mathf.Clamp01(jumpT / JUMP_DUR)) * JUMP_H; }
        runnerLean = Mathf.Lerp(runnerLean, 0f, dt * 6f);
        if (runner != null)
        {
            runner.localPosition = new Vector3(0f, bob + jy, STRIKE_Z);
            float lean = 12f + (jumpT < JUMP_DUR ? 18f : 0f) + runnerLean * 40f;
            runner.localRotation = Quaternion.Euler(lean, 0f, 0f);
        }

        // runner emissive: fever gold else cyan
        if (runnerBodyMat != null && runnerBodyMat.HasProperty("_EmissionColor"))
        {
            Color baseC = fever ? new Color(1f, 0.8f, 0.3f) : new Color(0.25f, 0.95f, 1f);
            runnerBodyMat.SetColor("_EmissionColor", baseC * (1.3f + 0.4f * Mathf.Sin(Time.time * 8f)));
        }
        if (runnerGlow != null)
        {
            var gm = runnerGlow.GetComponent<Renderer>().sharedMaterial;
            gm.color = fever ? new Color(1f, 0.8f, 0.3f, 0.7f) : new Color(0.3f, 0.9f, 1f, 0.6f);
        }
        // fever trail (kept sparse so the lane stays readable)
        if (fever && state == State.Play && Time.frameCount % 7 == 0)
            Juice.Pop(runner.position + Vector3.up * 0.9f, new Color(1f, 0.75f, 0.3f), 2);

        // strike ring pulse on the beat
        float beatPhase = state == State.Play ? Mathf.Repeat((songTime - LEAD) / BEAT, 1f) : Mathf.Repeat(Time.time / BEAT, 1f);
        float pulse = Mathf.Exp(-beatPhase * 5f);
        if (strikeRing != null)
        {
            float s = LANE_HW * 2.05f * (1f + pulse * 0.12f);
            strikeRing.localScale = new Vector3(s, s, 1f);
            Color rc = fever ? new Color(1f, 0.85f, 0.4f) : new Color(0.6f, 0.95f, 1f);
            strikeRingMat.color = new Color(rc.r, rc.g, rc.b, 0.55f + 0.4f * pulse);
        }

        // note ring telegraph: contracts to tightest at the strike line
        for (int i = 0; i < notes.Count; i++)
        {
            var n = notes[i];
            float dtl = n.arrival - songTime;                 // >0 approaching
            float ringScale = LANE_HW * (1.1f + Mathf.Clamp01(dtl / APPROACH_TIME) * 2.2f);
            n.ring.localScale = new Vector3(ringScale, ringScale, 1f);
            float a = n.judged ? 0.2f : 0.85f;
            var rc = n.ringMat.color; n.ringMat.color = new Color(rc.r, rc.g, rc.b, a);
            // bob the bar a touch for life
            var bp = n.bar.localPosition; bp.y = 0.55f + Mathf.Sin(Time.time * 6f + i) * 0.04f; n.bar.localPosition = bp;
        }

        // scrollers
        ScrollDecor();

        if (judgeTimer > 0f) judgeTimer -= dt;

        // fever screen tint
        if (feverTintMat != null) feverTintMat.color = new Color(1f, 0.6f, 0.2f, feverAmt * 0.1f);

        FrameCamera(dt);
        LayoutHud();
    }

    void ScrollDecor()
    {
        float scroll = songTime * NOTE_SPEED;
        float gap = BEAT * NOTE_SPEED;
        for (int i = 0; i < rungs.Length; i++)
        {
            float z = Mod(i * gap - scroll, rungSpan);
            // place in front so newest are far; map [0,span) to [DESPAWN, DESPAWN+span)
            float zz = DESPAWN_Z + z;
            rungs[i].localPosition = new Vector3(0f, 0.012f, zz);
            // brighten as it crosses the strike line
            float near = Mathf.Clamp01(1f - Mathf.Abs(zz - STRIKE_Z) / 2.5f);
            Color bc = fever ? new Color(1f, 0.8f, 0.4f) : new Color(0.3f, 0.6f, 0.95f);
            rungMats[i].color = new Color(bc.r, bc.g, bc.b, 0.28f + near * 0.5f);
        }
        float pgap = 4.5f;
        for (int i = 0; i < pylonsL.Length; i++)
        {
            float z = Mod(i * pgap - scroll, pylonSpan);
            float zz = DESPAWN_Z + z;
            pylonsL[i].localPosition = new Vector3(-LANE_HW - 0.5f, 1.2f, zz);
            pylonsR[i].localPosition = new Vector3(LANE_HW + 0.5f, 1.2f, zz);
        }
    }

    static float Mod(float a, float m) { float r = a % m; return r < 0f ? r + m : r; }

    void FrameCamera(float dt)
    {
        float aspect = (Screen.height > 0) ? (float)Screen.width / Screen.height : 1.6f;
        // portrait: pull back & up a touch so the approaching lane stays readable
        float port = Mathf.Clamp01((1.2f - aspect) / 0.8f);   // 0 at wide, 1 at tall
        float back = Mathf.Lerp(7.4f, 9.6f, port);
        float up   = Mathf.Lerp(4.4f, 5.4f, port);
        camComp.fieldOfView = Mathf.Lerp(56f, 66f, port);

        float shake = fever ? 0.04f : 0f;
        Vector3 target = new Vector3(0f, up, -back);
        cam.localPosition = Vector3.SmoothDamp(cam.localPosition, target, ref camVel, 0.2f, 200f, dt);
        cam.LookAt(new Vector3(0f, 1.1f, 11f));

        RenderSettings.fogStartDistance = 15f;
        RenderSettings.fogEndDistance = Mathf.Lerp(46f, 40f, port);

        float vHalf = camComp.fieldOfView * 0.5f * Mathf.Deg2Rad;
        float hz = 6.2f;
        halfH = Mathf.Tan(vHalf) * hz;
        halfW = halfH * aspect;
        hudScale = Mathf.Clamp(halfH / 5.4f, 0.85f, 1.3f);
    }

    void LayoutHud()
    {
        float pad = 0.5f * hudScale;
        bool portrait = halfW < halfH;

        Place(hudScore, new Vector3(-halfW + pad, halfH - pad, 6.2f), 34);
        Place(hudBest,  new Vector3(halfW - pad, halfH - pad, 6.2f), 24);
        Place(hudAcc,   new Vector3(halfW - pad, halfH - pad * 2.1f, 6.2f), 22);
        Place(comboText, new Vector3(0f, halfH * 0.42f, 6.2f), portrait ? 34 : 40);
        Place(judgeText, new Vector3(0f, -halfH * 0.16f, 6.15f), portrait ? 30 : 34);
        Place(banner, new Vector3(0f, halfH * 0.06f, 6.1f), 46);
        Place(hint, new Vector3(0f, -halfH + pad * 1.1f, 6.2f), 22);
        Place(dbg, new Vector3(-halfW + pad, halfH - pad * 3.4f, 6.0f), 16);

        hudScore.text = "SCORE " + score;
        hudBest.text = "BEST " + best;
        int total = pCount + gCount + mCount;
        float acc = total > 0 ? (pCount * 100f + gCount * 60f) / (total * 100f) * 100f : 100f;
        hudAcc.text = "ACC " + acc.ToString("0.0") + "%";

        if (state == State.Play && comboC >= 3)
        {
            comboText.text = "COMBO " + comboC + "   x" + mult.ToString("0.0") + (fever ? "  OVERDRIVE!" : "");
            comboText.color = fever ? new Color(1f, 0.85f, 0.35f) : new Color(0.5f, 0.95f, 1f);
            comboText.gameObject.SetActive(true);
        }
        else comboText.gameObject.SetActive(false);

        judgeText.gameObject.SetActive(judgeTimer > 0f && state == State.Play);

        if (bannerTimer > 0f) { bannerTimer -= Time.deltaTime; banner.gameObject.SetActive(true); }
        else if (state != State.Over) banner.gameObject.SetActive(false);

        if (state == State.Over)
        {
            banner.gameObject.SetActive(true);
            banner.text = portrait ? ("WIPEOUT\nSCORE " + score + "\nBEST " + best + "\nTAP / R")
                                   : ("WIPEOUT   SCORE " + score + "   BEST " + best + "   (TAP / R)");
            banner.fontSize = portrait ? 32 : 42;
            hint.gameObject.SetActive(false);
        }
        else
        {
            banner.fontSize = 46;
            hint.gameObject.SetActive(true);
            hint.text = attract ? "DEMO — tap / press a key to play"
                                : (portrait ? "TAP on the beat to VAULT"
                                            : "TAP (space / click / any key) the instant a hurdle hits the RING — vault on the beat");
        }

        // HP bar (full-width top strip)
        float barW = halfW * 1.5f;
        float barH = 0.26f * hudScale;
        float barY = halfH - pad * 2.9f;
        if (hpBarBG != null)
        {
            hpBarBG.localPosition = new Vector3(0f, barY, 6.15f);
            hpBarBG.localScale = new Vector3(barW + 0.14f, barH + 0.1f, 1f);
        }
        if (hpBarFill != null)
        {
            float f = Mathf.Clamp01(hp / HP_MAX);
            hpBarFill.localScale = new Vector3(Mathf.Max(0.001f, barW * f), barH, 1f);
            hpBarFill.localPosition = new Vector3(-barW * 0.5f + barW * f * 0.5f, barY, 6.14f);
            Color low = new Color(1f, 0.3f, 0.25f), ok = new Color(0.3f, 0.95f, 1f);
            hpFillMat.color = Color.Lerp(low, ok, Mathf.Clamp01((hp - 20f) / 40f));
        }

        if (showDbg)
        {
            dbg.text = string.Format(
                "fps {0:0}  state {1}  attract {2}\nsongT {3:0.0}  lv {4}  nextBeat {5}\nnotes {6}  pool {7}  speedMul {8:0.00}\ncombo {9}  mult {10:0.0}  fever {11}\nhp {12:0.0}  P {13} G {14} M {15}  acc {16:0.0}\njumpT {17:0.00}",
                fps, state, attract, songTime, Level(), nextBeat, notes.Count, pool.Count, speedMul,
                comboC, mult, fever, hp, pCount, gCount, mCount, (total > 0 ? acc : 100f), jumpT);
        }
    }

    void Place(TextMesh t, Vector3 lp, int size)
    {
        t.transform.localPosition = lp;
        t.transform.localRotation = Quaternion.identity;
        t.fontSize = size;
        t.characterSize = 0.026f * hudScale;
    }
}

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using SulfurVR.Input;
using UnityEngine;

namespace SulfurVR.Dev
{
    // Test runs only: plays a recorded headset session (motion.csv from SessionRecorder) back on the null headset, so
    // hands, weapons and the wrist gear can be checked with the real movements of a real player.
    // Head and both controllers (poses and finger curls) come from the recording; sticks and buttons do not.
    //   replay load <session folder or motion.csv>
    //   replay <t0> [t1] [speed]   play from t0 (seconds into the session) to t1, then hold the last frame
    //   replay hold <t>            hold one moment
    //   replay off
    internal sealed class SessionReplay : MonoBehaviour
    {
        private struct Frame
        {
            public float T;
            public bool HV, LV, RV, LS, RS;
            public Vector3 H, L, R;
            public Quaternion HQ, LQ, RQ;
            public float[] LC, RC;
        }

        private static readonly List<Frame> frames = new List<Frame>();
        private static bool active, playing;
        private static float time, end, speed = 1f;
        private static int index;

        private void Awake()
        {
            DevCommands.Register("replay", a =>
            {
                if (a.Length == 0) throw new Exception("replay load <path> | replay <t0> [t1] [speed] | replay hold <t> | replay off");
                switch (a[0])
                {
                    case "load": return Load(string.Join(" ", a, 1, a.Length - 1));
                    case "off": active = playing = false; VR.HeadRig.Instance?.Recenter(); return "replay off";
                    case "hold": Seek(P(a[1])); playing = false; Begin(); return $"holding {time:0.00} s";
                    case "info": return $"{frames.Count} frames, active {active}, playing {playing}, at {time:0.00} s";
                    default:
                        Seek(P(a[0]));
                        end = a.Length > 1 ? P(a[1]) : float.MaxValue;
                        speed = a.Length > 2 ? P(a[2]) : 1f;
                        playing = true;
                        Begin();
                        return $"playing from {time:0.00} s";
                }
            });
        }

        private static float P(string s) => float.Parse(s, CultureInfo.InvariantCulture);

        private static void Begin()
        {
            if (frames.Count == 0) throw new Exception("nothing loaded");
            active = true;
            VR.HeadRig.Instance?.Recenter(); // calibrate on the recorded head
        }

        private static string Load(string path)
        {
            if (Directory.Exists(path)) path = Path.Combine(path, "motion.csv");
            frames.Clear();
            using (var r = new StreamReader(path))
            {
                string[] head = r.ReadLine().Split(',');
                var col = new Dictionary<string, int>();
                for (int i = 0; i < head.Length; i++) col[head[i]] = i;
                bool curls = col.ContainsKey("lsk");
                string line;
                while ((line = r.ReadLine()) != null)
                {
                    string[] c = line.Split(',');
                    if (c.Length < head.Length) continue;
                    float F(string k) => float.Parse(c[col[k]], CultureInfo.InvariantCulture);
                    var f = new Frame
                    {
                        T = F("t"),
                        HV = c[col["hv"]] == "1", LV = c[col["lv"]] == "1", RV = c[col["rv"]] == "1",
                        H = new Vector3(F("hx"), F("hy"), F("hz")), HQ = new Quaternion(F("hqx"), F("hqy"), F("hqz"), F("hqw")),
                        L = new Vector3(F("lx"), F("ly"), F("lz")), LQ = new Quaternion(F("lqx"), F("lqy"), F("lqz"), F("lqw")),
                        R = new Vector3(F("rx"), F("ry"), F("rz")), RQ = new Quaternion(F("rqx"), F("rqy"), F("rqz"), F("rqw")),
                        LC = new float[5], RC = new float[5]
                    };
                    if (curls)
                    {
                        f.LS = c[col["lsk"]] == "1"; f.RS = c[col["rsk"]] == "1";
                        for (int i = 0; i < 5; i++) { f.LC[i] = F("lc" + i); f.RC[i] = F("rc" + i); }
                    }
                    frames.Add(f);
                }
            }
            return $"loaded {frames.Count} frames ({(frames.Count > 0 ? frames[frames.Count - 1].T : 0f):0} s) from {path}";
        }

        private static void Seek(float t)
        {
            time = t;
            index = 0;
            while (index < frames.Count - 1 && frames[index + 1].T <= t) index++;
        }

        private void Update()
        {
            if (!active || !playing) return;
            time += Time.unscaledDeltaTime * speed;
            if (time >= end) { time = end; playing = false; }
            while (index < frames.Count - 1 && frames[index + 1].T <= time) index++;
        }

        public static bool Head(out Vector3 pos, out Quaternion rot)
        {
            pos = Vector3.zero; rot = Quaternion.identity;
            if (!active || frames.Count == 0 || !frames[index].HV) return false;
            pos = frames[index].H; rot = frames[index].HQ;
            return true;
        }

        public static void Apply()
        {
            if (!active || frames.Count == 0) return;
            var f = frames[index];
            SteamVRInput.LeftHand = new SteamVRInput.HandPose { Valid = f.LV, Position = f.L, Rotation = f.LQ };
            SteamVRInput.RightHand = new SteamVRInput.HandPose { Valid = f.RV, Position = f.R, Rotation = f.RQ };
            SteamVRInput.SkeletalLeft = f.LS; SteamVRInput.SkeletalRight = f.RS;
            SteamVRInput.SkelFrameLeft = default; SteamVRInput.SkelFrameRight = default; // not recorded yet: the mod's own guess
            Array.Copy(f.LC, SteamVRInput.CurlLeft, 5);
            Array.Copy(f.RC, SteamVRInput.CurlRight, 5);
        }
    }
}

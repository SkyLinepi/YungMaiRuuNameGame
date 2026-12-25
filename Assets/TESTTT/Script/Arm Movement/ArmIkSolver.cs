using System;
using UnityEngine;

// Shared zero-GC arm IK helper for CrawlSystem and Grabbing_System (flat or nested rigs).
public class ArmIkSolver
{
    private struct Bone
    {
        public Transform tf;
        public Rigidbody rb;
        public Joint joint;
        public CharacterJoint charJoint;
        public Rigidbody connectedBody;
        public Vector3 scaledStartAnchor, localConnectedAnchor, prevDir;
        public float length;
        public Quaternion prevRot;
        public bool savedKinematic, savedProjection;
        public RigidbodyInterpolation savedInterp;
    }

    private Bone[] bones = new Bone[6];
    private Vector3[] pts = new Vector3[7];
    private float[] lens = new float[6];
    private int count, segCount;

    public bool IsActive { get; private set; }
    public bool HasChain { get; private set; }
    public float TotalLength { get; private set; }
    public Vector3 HandStartAnchor => (HasChain && count >= 1) ? bones[0].scaledStartAnchor : Vector3.zero;

    public void Begin(Rigidbody[] chain, Rigidbody fallbackHandRb)
    {
        IsActive = HasChain = false;
        count = segCount = 0;
        TotalLength = 0f;

        if (chain == null || chain.Length == 0) { FreezeHandOnly(fallbackHandRb); return; }

        int n = chain.Length;
        bool valid = n >= 2;
        for (int i = 0; i < n && valid; i++)
        {
            Joint j = chain[i] != null ? chain[i].GetComponent<Joint>() : null;
            if (j == null || j.connectedBody == null) { valid = false; break; }
            if (i == 0) continue;

            Joint childJ = chain[i - 1].GetComponent<Joint>();
            if (childJ == null || childJ.connectedBody != chain[i] ||
                Vector3.Scale(childJ.connectedAnchor - j.anchor, chain[i].transform.lossyScale).sqrMagnitude < 1e-6f)
                valid = false;
        }
        if (!valid) { FreezeHandOnly(fallbackHandRb); return; }

        if (bones.Length < n) Array.Resize(ref bones, n);
        if (pts.Length < n + 1) Array.Resize(ref pts, n + 1);
        if (lens.Length < n) Array.Resize(ref lens, n);

        for (int i = 0; i < n; i++)
        {
            Rigidbody rb = chain[i];
            Joint j = rb.GetComponent<Joint>();
            Vector3 scale = rb.transform.lossyScale;
            Vector3 dir = i > 0 ? Vector3.Scale(bones[i - 1].joint.connectedAnchor - j.anchor, scale) : Vector3.zero;
            float len = i > 0 ? dir.magnitude : 0f;
            TotalLength += len;
            Capture(ref bones[i], rb, j, Vector3.Scale(j.anchor, scale), dir, len);
        }

        count = n;
        segCount = n - 1;
        IsActive = HasChain = true;
        for (int s = 0; s < segCount; s++) lens[s] = bones[(n - 1) - s].length;
    }

    public void SeedPoints(Vector3 shoulder)
    {
        if (!HasChain) return;
        pts[0] = shoulder;
        for (int s = 0; s < segCount; s++)
        {
            ref Bone b = ref bones[(count - 1) - s];
            pts[s + 1] = b.tf.position + b.prevRot * b.scaledStartAnchor + b.prevDir * b.length;
        }
    }

    // Computes an elbow pole that bends outward/up (or outward/down when bendUp is false)
    public Vector3 ComputePole(Vector3 shoulder, Vector3 wrist, Transform bodyTf, bool isLeft, bool bendUp, bool blendCurrent)
    {
        Vector3 bodyPos = bodyTf != null ? bodyTf.position : shoulder;
        Vector3 outward = shoulder - bodyPos;
        outward.y = 0f;
        if (outward.sqrMagnitude < 0.0001f)
        {
            Vector3 r = bodyTf != null ? bodyTf.right : Vector3.right;
            outward = isLeft ? -r : r;
            outward.y = 0f;
        }
        outward = outward.sqrMagnitude > 0.0001f ? outward.normalized : Vector3.right;
        Vector3 pole = ((bendUp ? Vector3.up * 0.85f : Vector3.down * 0.8f) + outward * 0.6f).normalized;

        if (blendCurrent && segCount == 2)
        {
            Vector3 sw = wrist - shoulder;
            float swSqr = sw.sqrMagnitude;
            Vector3 bend = swSqr > 1e-5f ? (pts[1] - shoulder) - sw * (Vector3.Dot(pts[1] - shoulder, sw) / swSqr) : Vector3.zero;
            if (bend.sqrMagnitude > 0.002f)
            {
                bend.Normalize();
                if (bendUp && bend.y < 0.2f) bend = (bend + Vector3.up * 0.7f).normalized;
                pole = (bend * 0.65f + pole * 0.35f).normalized;
            }
        }
        return pole;
    }

    public void Release()
    {
        if (!IsActive) return;
        IsActive = false;
        for (int i = 0; i < count; i++)
        {
            ref Bone b = ref bones[i];
            if (b.rb != null)
            {
                b.rb.isKinematic = b.savedKinematic;
                b.rb.interpolation = b.savedInterp;
                if (!b.rb.isKinematic) { b.rb.linearVelocity = Vector3.zero; b.rb.angularVelocity = Vector3.zero; }
            }
            if (b.charJoint != null) b.charJoint.enableProjection = b.savedProjection;
            b = default;
        }
        HasChain = false;
        count = segCount = 0;
        TotalLength = 0f;
    }

    public Vector3 GetShoulderPos(bool usePhysics, Vector3 fallback)
    {
        if (!HasChain || count < 2) return fallback;
        ref Bone top = ref bones[count - 1];
        if (top.connectedBody == null) return fallback;
        Transform t = top.connectedBody.transform;
        Vector3 off = Vector3.Scale(top.localConnectedAnchor, t.lossyScale);
        return usePhysics ? top.connectedBody.position + top.connectedBody.rotation * off : t.position + t.rotation * off;
    }

    public Vector3 GetWristPos(Vector3 handPos, Quaternion handRot) =>
        (HasChain && count >= 1) ? handPos + handRot * bones[0].scaledStartAnchor : handPos;

    public Vector3 ClampHandPos(Vector3 handPos, Quaternion handRot, Vector3 shoulder, float maxReach)
    {
        if (!HasChain || TotalLength < 0.01f) return handPos;
        Vector3 toWrist = GetWristPos(handPos, handRot) - shoulder;
        if (toWrist.sqrMagnitude <= maxReach * maxReach || toWrist.sqrMagnitude < 1e-8f) return handPos;
        return shoulder + toWrist.normalized * maxReach - handRot * bones[0].scaledStartAnchor;
    }

    public Vector3 SolveAndApply(Vector3 shoulder, Vector3 targetWrist, Quaternion handRot, Vector3 pole, bool usePhysics, Transform fallbackHand, Vector3 fallbackHandPos)
    {
        if (!HasChain)
        {
            if (IsActive && count >= 1) SetPose(ref bones[0], fallbackHandPos, handRot, usePhysics);
            else if (fallbackHand != null) fallbackHand.SetPositionAndRotation(fallbackHandPos, handRot);
            return fallbackHandPos;
        }

        pts[0] = shoulder;
        if (segCount == 1)
        {
            Vector3 d = targetWrist - shoulder;
            pts[1] = (d.magnitude > lens[0] && d.sqrMagnitude > 1e-8f) ? shoulder + d.normalized * lens[0] : targetWrist;
        }
        else if (segCount == 2)
        {
            Solve2Bone(shoulder, targetWrist, lens[0], lens[1], pole, out pts[1], out pts[2]);
        }
        else
        {
            SolveFabrik(shoulder, targetWrist, pole);
        }

        // Root -> tip so both nested and flat hierarchies align cleanly
        for (int s = 0; s < segCount; s++)
        {
            ref Bone b = ref bones[(count - 1) - s];
            Vector3 d = pts[s + 1] - pts[s];
            if (b.tf == null || d.sqrMagnitude < 1e-8f) continue;

            Vector3 dir = d.normalized;
            Quaternion rot = Quaternion.Normalize(Quaternion.FromToRotation(b.prevDir, dir) * b.prevRot);
            b.prevDir = dir;
            b.prevRot = rot;
            SetPose(ref b, pts[s] - rot * b.scaledStartAnchor, rot, usePhysics);
        }

        ref Bone hand = ref bones[0];
        Vector3 finalHandPos = pts[segCount] - handRot * hand.scaledStartAnchor;
        if (hand.tf != null) SetPose(ref hand, finalHandPos, handRot, usePhysics);
        return finalHandPos;
    }

    public void DrawGizmos(Color color)
    {
        if (!HasChain) return;
        Gizmos.color = color;
        for (int s = 0; s < segCount; s++)
        {
            Gizmos.DrawLine(pts[s], pts[s + 1]);
            Gizmos.DrawWireSphere(pts[s], 0.04f);
        }
    }

    private void FreezeHandOnly(Rigidbody handRb)
    {
        if (handRb == null) return;
        Capture(ref bones[0], handRb, null, Vector3.zero, Vector3.zero, 0f);
        count = 1;
        IsActive = true;
    }

    private static void Capture(ref Bone b, Rigidbody rb, Joint j, Vector3 startAnchor, Vector3 scaledDir, float len)
    {
        b.tf = rb.transform;
        b.rb = rb;
        b.joint = j;
        b.charJoint = j as CharacterJoint;
        b.connectedBody = j != null ? j.connectedBody : null;
        b.scaledStartAnchor = startAnchor;
        b.localConnectedAnchor = j != null ? j.connectedAnchor : Vector3.zero;
        b.length = len;
        b.prevRot = b.tf.rotation;
        b.prevDir = len > 0.001f ? b.tf.rotation * (scaledDir / len) : Vector3.down;
        b.savedKinematic = rb.isKinematic;
        b.savedInterp = rb.interpolation;
        b.savedProjection = b.charJoint != null && b.charJoint.enableProjection;

        if (!rb.isKinematic) { rb.linearVelocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
        if (b.charJoint != null) b.charJoint.enableProjection = false;
        rb.interpolation = RigidbodyInterpolation.None;
        rb.isKinematic = true;
    }

    private static void Solve2Bone(Vector3 s, Vector3 w, float l1, float l2, Vector3 pole, out Vector3 elbow, out Vector3 outW)
    {
        Vector3 toW = w - s;
        float dist = toW.magnitude;
        Vector3 sw = dist > 1e-5f ? toW / dist : Vector3.down;
        float maxR = Mathf.Max(0.01f, (l1 + l2) * 0.998f);
        float d = Mathf.Clamp(dist, Mathf.Abs(l1 - l2) + 0.01f, maxR);
        float cosA = Mathf.Clamp((l1 * l1 + d * d - l2 * l2) / (2f * l1 * d), -1f, 1f);
        float sinA = Mathf.Sqrt(Mathf.Max(0f, 1f - cosA * cosA));

        Vector3 bend = pole - sw * Vector3.Dot(pole, sw);
        if (bend.sqrMagnitude < 1e-5f) bend = Vector3.Cross(sw, Vector3.right);
        if (bend.sqrMagnitude < 1e-5f) bend = Vector3.Cross(sw, Vector3.forward);

        elbow = s + (sw * cosA + bend.normalized * sinA) * l1;
        outW = dist > maxR ? s + sw * maxR : w;
    }

    private void SolveFabrik(Vector3 shoulder, Vector3 wrist, Vector3 pole)
    {
        int n = segCount;
        Vector3 toT = wrist - shoulder;
        float dist = toT.magnitude;
        float maxR = Mathf.Max(0.01f, TotalLength * 0.998f);
        if (dist >= maxR && dist > 1e-5f)
        {
            Vector3 dir = toT / dist;
            pts[0] = shoulder;
            for (int i = 0; i < n; i++) pts[i + 1] = pts[i] + dir * lens[i];
            return;
        }

        Vector3 sw = dist > 1e-5f ? toT / dist : Vector3.down;
        for (int i = 1; i < n; i++)
        {
            Vector3 off = pts[i] - shoulder;
            if ((off - sw * Vector3.Dot(off, sw)).sqrMagnitude < 0.0004f)
                pts[i] += pole * (0.04f * TotalLength);
        }

        for (int iter = 0; iter < 5; iter++)
        {
            pts[n] = wrist;
            for (int i = n - 1; i >= 0; i--)
            {
                Vector3 d = pts[i] - pts[i + 1];
                if (d.sqrMagnitude > 1e-8f) pts[i] = pts[i + 1] + d.normalized * lens[i];
            }
            pts[0] = shoulder;
            for (int i = 0; i < n; i++)
            {
                Vector3 d = pts[i + 1] - pts[i];
                if (d.sqrMagnitude > 1e-8f) pts[i + 1] = pts[i] + d.normalized * lens[i];
            }
        }
    }

    private static void SetPose(ref Bone b, Vector3 pos, Quaternion rot, bool usePhysics)
    {
        if (usePhysics && b.rb != null) { b.rb.position = pos; b.rb.rotation = rot; }
        else if (b.tf != null) b.tf.SetPositionAndRotation(pos, rot);
    }
}

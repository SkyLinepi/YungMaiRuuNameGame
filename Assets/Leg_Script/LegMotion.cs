using UnityEngine;

// F kicks nearby rigidbodies. Walking remains controlled by the Animator.
[DefaultExecutionOrder(10000)]
public class LegMotion : MonoBehaviour
{
    public Transform rightHip, rightKnee, kickOrigin;
    public KeyCode kickKey = KeyCode.F;
    public float duration = 0.55f, hipAngle = 45f, kneeAngle = 25f;
    public float hipSign = 1f, kneeSign = -1f;
    public float reach = 0.9f, radius = 0.4f, height = 0.35f, kickForce = 4f;
    public LayerMask kickable = ~0;
    public bool testKickOnStart = false;
    public KeyCode testKey = KeyCode.T;
    Rigidbody self;
    float elapsed = -1f;
    bool hit, applied;
    Quaternion hipBase, kneeBase;
    void Awake() { self = GetComponentInParent<Rigidbody>(); }
    void Start() { if (testKickOnStart) BeginKick(); }
    void BeginKick()
    {
        if (elapsed >= 0f) return;
        elapsed = 0f; hit = false;
        Debug.Log("Kick started. Hip: " + (rightHip ? rightHip.name : "not assigned"), this);
    }
    void Update()
    {
        Restore();
        if (Input.GetKeyDown(kickKey)) BeginKick();
        if (Input.GetKeyDown(testKey)) { Debug.Log("Testing kick detection", this); KickObject(); }
        if (elapsed >= 0f) elapsed += Time.deltaTime;
        if (elapsed >= Mathf.Max(0.1f, duration)) elapsed = -1f;
    }
    void LateUpdate()
    {
        if (elapsed < 0f) return;
        float t = Mathf.Clamp01(elapsed / Mathf.Max(0.1f, duration));
        if (rightHip && rightKnee)
        {
            hipBase = rightHip.localRotation; kneeBase = rightKnee.localRotation;
            float wind = t < .25f ? Mathf.Sin(t / .25f * Mathf.PI * .5f) : 0f;
            float strike = t < .25f ? 0f : t < .55f ? Mathf.SmoothStep(0f, 1f, (t - .25f) / .3f) : 1f - Mathf.SmoothStep(0f, 1f, (t - .55f) / .45f);
            rightHip.rotation = Quaternion.AngleAxis((-hipAngle * strike + 12f * wind) * hipSign, transform.right) * rightHip.rotation;
            rightKnee.rotation = Quaternion.AngleAxis((kneeAngle * wind - 8f * strike) * kneeSign, transform.right) * rightKnee.rotation;
            applied = true;
        }
        if (!hit && t >= .45f) { hit = true; KickObject(); }
    }
    Vector3 Center()
    {
        return (kickOrigin ? kickOrigin.position : transform.position + Vector3.up * height) + transform.forward * reach;
    }
    void KickObject()
    {
        Vector3 center = Center();
        Collider[] cols = Physics.OverlapSphere(center, radius, kickable, QueryTriggerInteraction.Ignore);
        Rigidbody best = null; float dist = float.PositiveInfinity;
        foreach (Collider c in cols)
        {
            Rigidbody r = c.attachedRigidbody;
            if (!r || r == self || r.isKinematic || c.transform.IsChildOf(transform)) continue;
            float d = (c.ClosestPoint(center) - center).sqrMagnitude;
            if (d < dist) { dist = d; best = r; }
        }
        if (best) { best.AddForce(transform.forward * kickForce, ForceMode.Impulse); Debug.Log("Kicked: " + best.name, best); }
        else Debug.Log("Kick: no dynamic Rigidbody in range.", this);
    }
    void Restore()
    {
        if (!applied) return;
        if (rightHip) rightHip.localRotation = hipBase;
        if (rightKnee) rightKnee.localRotation = kneeBase;
        applied = false;
    }
    void OnDisable() { Restore(); elapsed = -1f; }
    void OnDrawGizmosSelected() { Gizmos.color = Color.yellow; Gizmos.DrawWireSphere(Center(), radius); }
}

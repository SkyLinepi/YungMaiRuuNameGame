using System.Collections.Generic;
using UnityEngine;

public class Grabbing_System : MonoBehaviour
{
    public static Grabbing_System Instance { get; private set; }

    private struct GrabSlot
    {
        public GameObject obj;
        public Transform originalParent;
        public Rigidbody rb;
        public Collider[] cols;
        public bool savedKinematic;
        public Vector3 savedPos;
        public Quaternion savedRot;
        public bool HasObject => obj != null;
    }

    private struct IgnoredRelease
    {
        public GameObject obj;
        public Collider[] cols;
        public float timer;
    }

    [Header("Grab Area")]
    public Transform leftHandPosition;
    public Transform rightHandPosition;
    [Min(0.05f)] public float GrabRange = 1f;
    public LayerMask grabbableLayer;

    [Header("Charged Throw (Start >= 90° Behind Shoulder)")]
    [Min(0f)] public float ThrowStartAngle = 90f;
    [Min(0f)] public float MinThrowSpeed = 6f;
    [Min(0f)] public float MaxThrowSpeed = 24f;
    [Min(0f)] public float ThrowMultiplier = 1f;
    [Range(0f, 1f)] public float ThrowUpwardLift = 0.3f;

    [Header("Auto Throw Arm Whip")]
    [Tooltip("Disables HandFollowMouse for this duration so Grabbing_System whips the arm forward.")]
    [Min(0.02f)] public float ThrowFollowDuration = 0.1f;
    [Min(10f)] public float ThrowWhipAcceleration = 180f;
    [Min(1f)] public float ThrowWhipSpeed = 28f;

    [Header("Crawl Priority")]
    [Min(0.05f)] public float HoldToCrawlTime = 0.25f;

    private HandFollowMouse handFollow;
    private Transform characterRoot;
    private Collider[] charCols;
    private GrabSlot leftSlot, rightSlot;
    private readonly List<IgnoredRelease> pendingReleases = new List<IgnoredRelease>(4);
    private int lastClickFrame = -1;
    private bool lastClickGrabbed, waitingForCrawl, pendingIsLeft;
    private float holdTimer;

    // Auto throw-whip state
    private bool whipping;
    private float whipTimer, whipStartAngle, whipEndAngle, whipReach;
    private Vector3 whipFwd;
    private Transform whipAnchor;
    private Rigidbody[] whipBodies;

    private readonly Collider[] overlapHits = new Collider[16];
    private bool HoldingAny => leftSlot.HasObject || rightSlot.HasObject;

    void Awake() { if (Instance != null && Instance != this) { Destroy(this); return; } Instance = this; }
    void OnDestroy() { EndThrowWhip(true); RestoreAllPendingCollisions(); if (Instance == this) Instance = null; }

    void Start()
    {
        handFollow = HandFollowMouse.Instance != null ? HandFollowMouse.Instance : FindFirstObjectByType<HandFollowMouse>();
        if (handFollow != null)
        {
            if (leftHandPosition == null) leftHandPosition = handFollow.LeftHand;
            if (rightHandPosition == null) rightHandPosition = handFollow.RightHand;
        }
        characterRoot = (leftHandPosition != null ? leftHandPosition : (rightHandPosition != null ? rightHandPosition : transform)).root;
        charCols = characterRoot.GetComponentsInChildren<Collider>();
    }

    void OnDisable()
    {
        EndThrowWhip(true);
        RestoreAllPendingCollisions();
        if (handFollow != null) handFollow.SetGrabStretch(false);
    }

    void Update()
    {
        if (handFollow == null) handFollow = HandFollowMouse.Instance;
        TickPendingCollisions(Time.deltaTime);

        if (Input.GetMouseButtonDown(0)) TryConsumeClickForGrab();

        if (waitingForCrawl)
        {
            if (!Input.GetMouseButton(0)) waitingForCrawl = false;
            else if ((holdTimer += Time.deltaTime) >= HoldToCrawlTime)
            {
                waitingForCrawl = false;
                CrawlSystem crawl = CrawlSystem.Instance;
                if (crawl != null && crawl.HasFloorUnderActiveHand())
                { Drop(pendingIsLeft, true); crawl.TryStartCrawl(); return; }
            }
        }

        if (Input.GetMouseButtonUp(1) && handFollow != null)
            Drop(handFollow.IsLeftHand, false);
    }

    void FixedUpdate()
    {
        if (!whipping) return;
        if (CrawlSystem.Instance != null && CrawlSystem.Instance.IsCrawling) { EndThrowWhip(false); return; }

        float dt = Time.fixedDeltaTime;
        float progress = 1f - Mathf.Clamp01(whipTimer / Mathf.Max(ThrowFollowDuration, 0.001f));
        float rad = Mathf.Lerp(whipStartAngle, whipEndAngle, progress) * Mathf.Deg2Rad;
        Vector3 shoulder = whipAnchor != null ? whipAnchor.position : transform.position;
        Vector3 target = shoulder + (whipFwd * Mathf.Cos(rad) + Vector3.up * Mathf.Sin(rad)) * whipReach;
        Vector3 antiGrav = -Physics.gravity;

        if (whipBodies != null)
        {
            int n = whipBodies.Length;
            for (int i = 0; i < n; i++)
            {
                Rigidbody a = whipBodies[i];
                if (a == null || a.isKinematic) continue;
                float frac = (float)(n - i) / n;
                Vector3 desired = Vector3.ClampMagnitude((Vector3.Lerp(shoulder, target, frac) - a.position) / 0.03f, ThrowWhipSpeed * frac);
                Vector3 accel = Vector3.ClampMagnitude((desired - a.linearVelocity) * Mathf.Min(45f, 0.5f / dt), ThrowWhipAcceleration);
                if (a.useGravity) accel += antiGrav;
                a.AddForce(accel, ForceMode.Acceleration);
            }
        }

        whipTimer -= dt;
        if (whipTimer <= 0f) EndThrowWhip(true);
    }

    public bool TryConsumeClickForGrab()
    {
        if (lastClickFrame == Time.frameCount) return lastClickGrabbed;
        lastClickFrame = Time.frameCount;

        if (handFollow == null) handFollow = HandFollowMouse.Instance;
        bool useLeft = handFollow == null || handFollow.IsLeftHand;
        ref GrabSlot slot = ref (useLeft ? ref leftSlot : ref rightSlot);
        if (slot.HasObject) return lastClickGrabbed = true;

        lastClickGrabbed = TryGrab(useLeft);
        waitingForCrawl = lastClickGrabbed;
        pendingIsLeft = useLeft;
        holdTimer = 0f;
        return lastClickGrabbed;
    }

    private bool TryGrab(bool isLeft)
    {
        Transform hand = isLeft ? leftHandPosition : rightHandPosition;
        ref GrabSlot slot = ref (isLeft ? ref leftSlot : ref rightSlot);
        if (hand == null || slot.HasObject) return false;

        GameObject target = FindClosest(hand.position);
        if (target == null) return false;

        if (whipping) EndThrowWhip(true);

        Rigidbody rb = target.GetComponent<Rigidbody>();
        Collider[] cols = target.GetComponentsInChildren<Collider>();
        for (int i = pendingReleases.Count - 1; i >= 0; i--)
            if (pendingReleases[i].obj == target) pendingReleases.RemoveAt(i);
        SetIgnoreWithCharacter(cols, true);

        slot = new GrabSlot
        {
            obj = target, originalParent = target.transform.parent, rb = rb, cols = cols,
            savedPos = target.transform.position, savedRot = target.transform.rotation,
            savedKinematic = rb != null && rb.isKinematic
        };

        if (rb != null)
        {
            if (!rb.isKinematic) { rb.linearVelocity = Vector3.zero; rb.angularVelocity = Vector3.zero; }
            rb.isKinematic = true;
        }
        target.transform.SetParent(hand, true);
        target.transform.localPosition = Vector3.zero;
        target.transform.localRotation = Quaternion.identity;

        if (handFollow != null) handFollow.SetGrabStretch(true);
        return true;
    }

    private void Drop(bool isLeft, bool restorePose)
    {
        if (pendingIsLeft == isLeft) waitingForCrawl = false;
        ref GrabSlot slot = ref (isLeft ? ref leftSlot : ref rightSlot);
        if (!slot.HasObject) { slot = default; UpdateHandMode(); return; }

        Transform hand = isLeft ? leftHandPosition : rightHandPosition;
        float armAngle = GetArmBehindAngle(hand, out Vector3 fwd, out float stretch01, out float maxReach);
        bool doThrow = !restorePose && armAngle >= ThrowStartAngle;

        Transform t = slot.obj.transform;
        t.SetParent(slot.originalParent, true);
        if (restorePose) t.SetPositionAndRotation(slot.savedPos, slot.savedRot);

        if (slot.rb != null)
        {
            if (restorePose) { slot.rb.position = slot.savedPos; slot.rb.rotation = slot.savedRot; }
            slot.rb.isKinematic = slot.savedKinematic;
            if (!slot.rb.isKinematic)
            {
                if (doThrow)
                {
                    float maxAngle = handFollow != null ? Mathf.Max(handFollow.grabArcMaxAngle, ThrowStartAngle + 1f) : 160f;
                    float angle01 = Mathf.Clamp01((armAngle - ThrowStartAngle) / (maxAngle - ThrowStartAngle));
                    float charge01 = angle01 * Mathf.Lerp(0.5f, 1f, stretch01);
                    float speed = Mathf.Lerp(MinThrowSpeed, MaxThrowSpeed, charge01) * ThrowMultiplier;
                    Vector3 dir = new Vector3(fwd.x, ThrowUpwardLift, fwd.z).normalized;
                    slot.rb.linearVelocity = dir * speed;
                    slot.rb.angularVelocity = handFollow != null ? handFollow.HandAngularVelocity : Vector3.zero;
                }
                else
                {
                    slot.rb.linearVelocity = Vector3.zero;
                    slot.rb.angularVelocity = Vector3.zero;
                }
            }
        }

        if (restorePose) SetIgnoreWithCharacter(slot.cols, false);
        else if (slot.cols != null && slot.cols.Length > 0)
            pendingReleases.Add(new IgnoredRelease { obj = slot.obj, cols = slot.cols, timer = 0.25f });

        slot = default;
        if (doThrow) BeginThrowWhip(fwd, armAngle, maxReach);
        else UpdateHandMode();
    }

    private float GetArmBehindAngle(Transform hand, out Vector3 fwd, out float stretch01, out float maxReach)
    {
        fwd = handFollow != null ? handFollow.CharacterForward : transform.forward;
        fwd.y = 0f;
        fwd = fwd.sqrMagnitude > 0.0001f ? fwd.normalized : Vector3.forward;

        maxReach = handFollow != null ? (handFollow.grabLimitRange > 0f ? handFollow.grabLimitRange : handFollow.limitRange) : 1.6f;
        stretch01 = 0f;
        if (hand == null) return 0f;

        Vector3 shoulder = (handFollow != null && handFollow.ActiveAnchor != null) ? handFollow.ActiveAnchor.position : transform.position;
        Vector3 toHand = hand.position - shoulder;
        stretch01 = Mathf.Clamp01(toHand.magnitude / Mathf.Max(maxReach, 0.01f));

        // 0° = straight forward, 90° = straight overhead, 160°+ = wound behind head
        float angle = Mathf.Atan2(Vector3.Dot(toHand, Vector3.up), Vector3.Dot(toHand, fwd)) * Mathf.Rad2Deg;
        if (angle < -90f) angle += 360f;
        return angle;
    }

    private void BeginThrowWhip(Vector3 fwd, float startAngle, float reach)
    {
        if (handFollow == null || ThrowFollowDuration <= 0f) { UpdateHandMode(); return; }
        whipping = true;
        whipTimer = ThrowFollowDuration;
        whipStartAngle = startAngle;
        whipEndAngle = handFollow.grabArcMinAngle;
        whipReach = reach;
        whipFwd = fwd;
        whipAnchor = handFollow.ActiveAnchor;
        whipBodies = handFollow.ActiveArmBodies;

        handFollow.SetThrowWhipPause(true);
        handFollow.enabled = false;
    }

    private void EndThrowWhip(bool reenableHandFollow)
    {
        if (!whipping) return;
        whipping = false;
        whipBodies = null;
        whipAnchor = null;

        bool crawling = CrawlSystem.Instance != null && CrawlSystem.Instance.IsCrawling;
        if (handFollow != null)
        {
            handFollow.SetThrowWhipPause(false);
            if (!crawling)
            {
                handFollow.SetGrabStretch(HoldingAny);
                if (reenableHandFollow) handFollow.enabled = true;
            }
        }
    }

    private void SetIgnoreWithCharacter(Collider[] objCols, bool ignore)
    {
        if (objCols == null || charCols == null) return;
        for (int i = 0; i < objCols.Length; i++)
        {
            Collider a = objCols[i];
            if (a == null) continue;
            for (int j = 0; j < charCols.Length; j++)
            {
                Collider b = charCols[j];
                if (b != null && a != b) Physics.IgnoreCollision(a, b, ignore);
            }
        }
    }

    private void TickPendingCollisions(float dt)
    {
        for (int i = pendingReleases.Count - 1; i >= 0; i--)
        {
            IgnoredRelease r = pendingReleases[i];
            r.timer -= dt;
            if (r.timer <= 0f) { SetIgnoreWithCharacter(r.cols, false); pendingReleases.RemoveAt(i); }
            else pendingReleases[i] = r;
        }
    }

    private void RestoreAllPendingCollisions()
    {
        for (int i = 0; i < pendingReleases.Count; i++) SetIgnoreWithCharacter(pendingReleases[i].cols, false);
        pendingReleases.Clear();
    }

    private void UpdateHandMode() { if (handFollow != null) handFollow.SetGrabStretch(HoldingAny); }

    private GameObject FindClosest(Vector3 origin)
    {
        int n = Physics.OverlapSphereNonAlloc(origin, GrabRange, overlapHits, grabbableLayer, QueryTriggerInteraction.Ignore);
        GameObject best = null; float bestSqr = float.MaxValue;
        for (int i = 0; i < n; i++)
        {
            Collider c = overlapHits[i];
            if (c == null) continue;
            Transform t = c.attachedRigidbody != null ? c.attachedRigidbody.transform : c.transform;
            if ((characterRoot != null && t.IsChildOf(characterRoot)) || IsHeld(t.gameObject)) continue;
            float sqr = (t.position - origin).sqrMagnitude;
            if (sqr < bestSqr) { bestSqr = sqr; best = t.gameObject; }
        }
        return best;
    }

    private bool IsHeld(GameObject g) =>
        (leftSlot.obj != null && (g == leftSlot.obj || g.transform.IsChildOf(leftSlot.obj.transform))) ||
        (rightSlot.obj != null && (g == rightSlot.obj || g.transform.IsChildOf(rightSlot.obj.transform)));

#if UNITY_EDITOR
    void OnDrawGizmos()
    {
        Gizmos.color = Color.red;
        if (leftHandPosition != null) Gizmos.DrawWireSphere(leftHandPosition.position, GrabRange);
        if (rightHandPosition != null) Gizmos.DrawWireSphere(rightHandPosition.position, GrabRange);

        if (!Application.isPlaying || !HoldingAny) return;
        Transform hand = (handFollow != null && !handFollow.IsLeftHand) ? rightHandPosition : leftHandPosition;
        float angle = GetArmBehindAngle(hand, out Vector3 fwd, out float stretch01, out _);
        bool willThrow = angle >= ThrowStartAngle;
        float maxAngle = handFollow != null ? Mathf.Max(handFollow.grabArcMaxAngle, ThrowStartAngle + 1f) : 160f;
        float charge01 = willThrow ? Mathf.Clamp01((angle - ThrowStartAngle) / (maxAngle - ThrowStartAngle)) * Mathf.Lerp(0.5f, 1f, stretch01) : 0f;

        Vector3 dir = new Vector3(fwd.x, ThrowUpwardLift, fwd.z).normalized;
        Gizmos.color = willThrow ? Color.Lerp(Color.yellow, Color.red, charge01) : Color.cyan;
        if (hand != null) Gizmos.DrawRay(hand.position, dir * (willThrow ? Mathf.Lerp(0.6f, 2.2f, charge01) : 0.4f));
    }
#endif
}

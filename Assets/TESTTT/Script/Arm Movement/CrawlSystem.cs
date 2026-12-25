using System;
using UnityEngine;

public class CrawlSystem : MonoBehaviour
{
    public static CrawlSystem Instance { get; private set; }
    private enum Phase { None, Lowering, Crawling }

    [Header("References")]
    public Transform BodyToMove;
    public LayerMask GroundLayer = ~0;
    public Transform LeftHand;
    public Transform RightHand;

    [Header("Floor Detection (Sphere)")]
    [Min(0.05f)] public float FloorDetectDistance = 2.0f;
    [Min(0f)] public float RayStartOffset = 0.15f;
    [Min(0f)] public float HandSurfaceOffset = 0.02f;

    [Header("Smooth Hand Landing")]
    [Min(0.5f)] public float HandLowerSpeed = 4.5f;
    [Min(0.02f)] public float HandLowerSmoothTime = 0.12f;
    [Min(0.01f)] public float HandStickDistance = 0.08f;
    [Min(0.1f)] public float MaxLowerDuration = 0.7f;

    [Header("Soft Spring Crawl (XZ Only)")]
    [Min(0.1f)] public float CrawlSensitivity = 1.15f;
    [Min(0.1f)] public float MaxCrawlSpeed = 8.0f;
    [Min(0.02f)] public float CrawlSmoothTime = 0.14f;
    [Min(0f)] public float MaxCrawlReach = 0f;
    [Range(0.5f, 0.995f)] public float CrawlArmSlack = 0.94f;
    [Range(0.2f, 0.99f)] public float SoftEdgeStart = 0.72f;
    [Min(1f)] public float CrawlSpringStrength = 14f;
    [Min(0.5f)] public float CrawlSpringDamping = 5.5f;
    [Min(5f)] public float MaxBodyAcceleration = 55f;

    [Header("Anti-Sink Guard (All Time)")]
    public bool AlwaysKeepBodyAboveGround = true;
    public bool AlwaysKeepHandsAboveGround = true;
    public bool LockBodyYDuringCrawl = true;
    [Min(0f)] public float MinBodyGroundClearance = 0.05f;
    [Min(0f)] public float MinHandGroundClearance = 0.04f;

    public bool IsCrawling => phase != Phase.None;

    private HandFollowMouse handFollow;
    private BodyRotateSystem bodyRotate;
    private Camera mainCam;
    private Rigidbody bodyRb, leftHandRb, rightHandRb, activeHandRb;
    private Collider[] bodyCols, leftHandCols, rightHandCols;
    private Transform characterRoot, activeHand;

    private Phase phase = Phase.None;
    private float safeHorizReach, activeReach, bodyHalfHeight, lockedBodyY, lowerTime;
    private Vector3 ikPole = Vector3.up, ikHandTarget, landTarget, stuckPos, targetBodyXZ, lastDragDir;
    private Quaternion stuckRot = Quaternion.identity;
    private Vector2 lastMousePos;

    private readonly ArmIkSolver ik = new ArmIkSolver();
    private readonly Collider[] overlapCols = new Collider[16];
    private readonly RaycastHit[] rayHits = new RaycastHit[12];

    void Awake() { if (Instance != null && Instance != this) { Destroy(this); return; } Instance = this; }
    void OnDestroy() { if (Instance == this) Instance = null; }

    void Start()
    {
        handFollow = HandFollowMouse.Instance != null ? HandFollowMouse.Instance : FindFirstObjectByType<HandFollowMouse>();
        bodyRotate = BodyRotateSystem.Instance != null ? BodyRotateSystem.Instance : FindFirstObjectByType<BodyRotateSystem>();
        mainCam = Camera.main;
        if (handFollow != null)
        {
            if (BodyToMove == null) BodyToMove = handFollow.Anchor;
            if (LeftHand == null) LeftHand = handFollow.LeftHand;
            if (RightHand == null) RightHand = handFollow.RightHand;
        }
        ResolveRefs();
        characterRoot = (BodyToMove != null ? BodyToMove : (LeftHand != null ? LeftHand : transform)).root;
    }

    void OnDisable()
    {
        if (phase != Phase.None) StopCrawl(false, false);
        else SetExternalEnabled(true);
        if (handFollow != null) handFollow.SetHandFloorHeights(float.NegativeInfinity, float.NegativeInfinity);
    }

    void Update()
    {
        if (Input.GetMouseButtonDown(0))
        {
            if (Grabbing_System.Instance != null && Grabbing_System.Instance.TryConsumeClickForGrab()) return;
            TryStartLower();
        }
        if (phase == Phase.None) return;

        if (Input.GetMouseButtonUp(0) || !Input.GetMouseButton(0)) { StopCrawl(phase == Phase.Crawling, true); return; }

        if (phase == Phase.Lowering) { lowerTime += Time.deltaTime; UpdateLowering(Time.deltaTime); }
        else UpdateCrawlTarget();
    }

    void FixedUpdate()
    {
        if (AlwaysKeepBodyAboveGround || phase != Phase.None)
        { if (bodyRb == null) ResolveRefs(); GuardBody(phase != Phase.None && LockBodyYDuringCrawl); }

        if (AlwaysKeepHandsAboveGround)
        {
            if ((LeftHand != null && leftHandCols == null) || (RightHand != null && rightHandCols == null)) ResolveRefs();
            GuardHands();
        }
        else if (handFollow != null) handFollow.SetHandFloorHeights(float.NegativeInfinity, float.NegativeInfinity);

        if (phase == Phase.None) return;
        if (phase == Phase.Crawling && bodyRb != null)
        {
            if (bodyRb.isKinematic) bodyRb.MovePosition(StepBodyXZ(bodyRb.position, Time.fixedDeltaTime));
            else PullSpringXZ(Time.fixedDeltaTime);
        }
        ApplyIk(true);
    }

    void LateUpdate()
    {
        if (phase == Phase.None) return;
        if (phase == Phase.Crawling && bodyRb == null && BodyToMove != null)
        {
            Vector3 next = StepBodyXZ(BodyToMove.position, Time.deltaTime);
            if (AlwaysKeepBodyAboveGround && next.y < lockedBodyY) next.y = lockedBodyY;
            BodyToMove.position = next;
        }
        ApplyIk(false);
    }

    public bool HasFloorUnderActiveHand()
    {
        ResolveRefs();
        Transform hand = GetActiveHand();
        if (hand == null || (bodyRb == null && BodyToMove == null)) return false;
        return TryFindSurfaceInSphere(hand.position, GetHandOffset(hand), out _);
    }

    public void TryStartCrawl() => TryStartLower();

    private void ResolveRefs()
    {
        if (bodyRb == null)
            bodyRb = (handFollow != null && handFollow.BodyRigidbody != null && (BodyToMove == null || BodyToMove == handFollow.Anchor))
                ? handFollow.BodyRigidbody : (BodyToMove != null ? BodyToMove.GetComponentInParent<Rigidbody>() : null);
        if (bodyCols == null)
        {
            Transform bt = bodyRb != null ? bodyRb.transform : BodyToMove;
            if (bt != null) { bodyCols = CollectCols(bt, bodyRb); bodyHalfHeight = GetBottomOffset(bt, bodyCols); }
        }
        if (LeftHand != null && leftHandCols == null) { leftHandRb = LeftHand.GetComponent<Rigidbody>(); leftHandCols = CollectCols(LeftHand, leftHandRb); }
        if (RightHand != null && rightHandCols == null) { rightHandRb = RightHand.GetComponent<Rigidbody>(); rightHandCols = CollectCols(RightHand, rightHandRb); }
    }

    private static Collider[] CollectCols(Transform root, Rigidbody owner)
    {
        Collider[] all = root.GetComponentsInChildren<Collider>();
        int n = 0;
        for (int i = 0; i < all.Length; i++) if (all[i] != null && !all[i].isTrigger && all[i].attachedRigidbody == owner) n++;
        if (n == 0) return Array.Empty<Collider>();
        var res = new Collider[n];
        for (int i = 0, k = 0; i < all.Length; i++) if (all[i] != null && !all[i].isTrigger && all[i].attachedRigidbody == owner) res[k++] = all[i];
        return res;
    }

    private static float GetBottomOffset(Transform tf, Collider[] cols)
    {
        if (tf == null || cols == null || cols.Length == 0) return 0f;
        float minY = float.MaxValue; bool any = false;
        for (int i = 0; i < cols.Length; i++)
            if (cols[i] != null && cols[i].enabled && cols[i].bounds.min.y < minY) { minY = cols[i].bounds.min.y; any = true; }
        return any && tf.position.y > minY ? tf.position.y - minY : 0f;
    }

    private Transform GetActiveHand() => handFollow != null
        ? (handFollow.ActiveHand != null ? handFollow.ActiveHand : (handFollow.IsLeftHand ? LeftHand : RightHand))
        : (LeftHand != null ? LeftHand : RightHand);

    private float GetHandOffset(Transform hand) =>
        GetBottomOffset(hand, hand == LeftHand ? leftHandCols : (hand == RightHand ? rightHandCols : null)) +
        Mathf.Max(HandSurfaceOffset, MinHandGroundClearance);

    private Vector3 BodyFallbackPos() =>
        bodyRb != null ? bodyRb.position : (BodyToMove != null ? BodyToMove.position : transform.position);

    private Vector3 ShoulderPos(bool usePhysics) =>
        ik.GetShoulderPos(usePhysics, (handFollow != null && handFollow.ActiveAnchor != null) ? handFollow.ActiveAnchor.position : BodyFallbackPos());

    private void TryStartLower()
    {
        if (phase != Phase.None) return;
        if (mainCam == null) mainCam = Camera.main;
        ResolveRefs();

        Transform hand = GetActiveHand();
        if (hand == null || (bodyRb == null && BodyToMove == null)) return;
        if (!TryFindSurfaceInSphere(hand.position, GetHandOffset(hand), out landTarget)) return;

        activeHand = hand;
        activeHandRb = (handFollow != null && handFollow.ActiveHand == hand) ? handFollow.ActiveHandRigidbody : hand.GetComponent<Rigidbody>();
        bodyHalfHeight = GetBottomOffset(bodyRb != null ? bodyRb.transform : BodyToMove, bodyCols);
        lockedBodyY = ComputeSafeBodyY(BodyFallbackPos());

        SetExternalEnabled(false);
        if (handFollow != null) handFollow.SetCrawlMode(true, false, LockBodyYDuringCrawl);

        ik.Begin(handFollow != null ? handFollow.ActiveArmBodies : null, activeHandRb);
        ikHandTarget = activeHandRb != null ? activeHandRb.position : activeHand.position;
        stuckRot = activeHandRb != null ? activeHandRb.rotation : activeHand.rotation;

        if (ik.HasChain)
        {
            Vector3 sh = ShoulderPos(false);
            ik.SeedPoints(sh);
            ikPole = ik.ComputePole(sh, ik.GetWristPos(ikHandTarget, stuckRot), bodyRb != null ? bodyRb.transform : BodyToMove, handFollow != null && handFollow.IsLeftHand, true, true);
        }

        lowerTime = 0f;
        phase = Phase.Lowering;
        if ((ikHandTarget - ik.ClampHandPos(landTarget, stuckRot, ShoulderPos(false), ik.TotalLength * CrawlArmSlack)).sqrMagnitude <= HandStickDistance * HandStickDistance)
            BeginCrawl();
    }

    private void UpdateLowering(float dt)
    {
        if (activeHand == null) { StopCrawl(false, true); return; }
        Vector3 goal = ik.ClampHandPos(landTarget, stuckRot, ShoulderPos(false), ik.TotalLength * CrawlArmSlack);
        float t = HandLowerSmoothTime > 0.0001f ? 1f - Mathf.Exp(-dt / HandLowerSmoothTime) : 1f;
        ikHandTarget = Vector3.MoveTowards(ikHandTarget, Vector3.Lerp(ikHandTarget, goal, t), HandLowerSpeed * dt);
        if ((ikHandTarget - goal).sqrMagnitude <= HandStickDistance * HandStickDistance || lowerTime >= MaxLowerDuration) BeginCrawl();
    }

    private void BeginCrawl()
    {
        if (activeHand == null) { StopCrawl(false, true); return; }
        stuckPos = ikHandTarget;
        Vector3 bp = BodyFallbackPos();
        lockedBodyY = ComputeSafeBodyY(bp);
        targetBodyXZ = new Vector3(bp.x, 0f, bp.z);

        Vector3 sh = ShoulderPos(false), wr = ik.GetWristPos(stuckPos, stuckRot);
        float dy = sh.y - wr.y;
        float hDist = Mathf.Sqrt((sh.x - wr.x) * (sh.x - wr.x) + (sh.z - wr.z) * (sh.z - wr.z));
        float max3D = (ik.HasChain && ik.TotalLength > 0.05f)
            ? (MaxCrawlReach > 0f ? Mathf.Min(MaxCrawlReach, ik.TotalLength) : ik.TotalLength)
            : (MaxCrawlReach > 0f ? MaxCrawlReach : (handFollow != null ? handFollow.limitRange : 1.6f));
        float safeSq = (max3D * CrawlArmSlack) * (max3D * CrawlArmSlack) - dy * dy;

        safeHorizReach = safeSq > 0.04f ? Mathf.Sqrt(safeSq) : 0.2f;
        activeReach = Mathf.Max(safeHorizReach, hDist);
        lastMousePos = Input.mousePosition;
        phase = Phase.Crawling;
        if (handFollow != null) handFollow.SetCrawlMode(true, true, LockBodyYDuringCrawl);
    }

    private void StopCrawl(bool switchHand, bool recoverZ)
    {
        phase = Phase.None;
        ik.Release();
        activeHand = null; activeHandRb = null;
        lastDragDir = Vector3.zero;

        if (handFollow != null) { handFollow.SetCrawlMode(false, false, false); if (switchHand) handFollow.ToggleHand(); }
        SetExternalEnabled(true);
        if (recoverZ && bodyRotate != null) bodyRotate.RequestRecoverZ();
    }

    private void SetExternalEnabled(bool state)
    {
        if (handFollow == null) handFollow = HandFollowMouse.Instance;
        if (bodyRotate == null) bodyRotate = BodyRotateSystem.Instance;
        if (handFollow != null) handFollow.enabled = state;
        if (bodyRotate != null) bodyRotate.enabled = state;
    }

    private void ApplyIk(bool usePhysics)
    {
        if (activeHand != null)
            ik.SolveAndApply(ShoulderPos(usePhysics), ik.GetWristPos(ikHandTarget, stuckRot), stuckRot, ikPole, usePhysics, activeHand, ikHandTarget);
    }

    private bool TryFindSurfaceInSphere(Vector3 center, float offset, out Vector3 targetPos)
    {
        targetPos = center;
        int n = Physics.OverlapSphereNonAlloc(center, FloorDetectDistance, overlapCols, GroundLayer, QueryTriggerInteraction.Ignore);
        float bestSqr = float.MaxValue; bool found = false;

        for (int i = 0; i < n; i++)
        {
            Collider col = overlapCols[i];
            if (col == null || (characterRoot != null && col.transform.IsChildOf(characterRoot))) continue;
            if (!TryClosestPoint(col, center, out Vector3 pt, out Vector3 normal)) continue;
            float sqr = (pt - center).sqrMagnitude;
            if (sqr > FloorDetectDistance * FloorDetectDistance || sqr >= bestSqr) continue;
            bestSqr = sqr; targetPos = pt + normal * offset; found = true;
        }
        return found;
    }

    private bool TryClosestPoint(Collider col, Vector3 pos, out Vector3 pt, out Vector3 normal)
    {
        if (!(col is TerrainCollider) && !(col is MeshCollider mc && !mc.convex))
        {
            pt = col.ClosestPoint(pos);
            Vector3 d = pos - pt;
            if (d.sqrMagnitude > 1e-6f) { normal = d.normalized; return true; }
        }
        float up = Mathf.Max(RayStartOffset, 0.5f) + 0.5f;
        if (col.Raycast(new Ray(pos + Vector3.up * up, Vector3.down), out RaycastHit hit, FloorDetectDistance + up))
        { pt = hit.point; normal = hit.normal.sqrMagnitude > 1e-4f ? hit.normal : Vector3.up; return true; }
        pt = pos; normal = Vector3.up; return false;
    }

    private bool TryDetectFloorY(Vector3 pos, float above, float maxFloorY, float maxDist, out float floorY)
    {
        floorY = float.NegativeInfinity;
        int n = Physics.RaycastNonAlloc(new Vector3(pos.x, pos.y + above, pos.z), Vector3.down, rayHits, maxDist, GroundLayer, QueryTriggerInteraction.Ignore);
        bool found = false;
        for (int i = 0; i < n; i++)
        {
            RaycastHit h = rayHits[i];
            if (h.collider == null || (characterRoot != null && h.transform.IsChildOf(characterRoot)) || h.point.y > maxFloorY) continue;
            if (h.point.y > floorY) { floorY = h.point.y; found = true; }
        }
        return found;
    }

    private float ComputeSafeBodyY(Vector3 pos)
    {
        float b = Mathf.Max(bodyHalfHeight, 0.5f);
        return TryDetectFloorY(pos, b + 0.8f, pos.y + b + 0.5f, b + 0.8f + Mathf.Max(FloorDetectDistance, bodyHalfHeight + 2f), out float fy)
            ? Mathf.Max(pos.y, fy + bodyHalfHeight + MinBodyGroundClearance) : pos.y;
    }

    private void GuardBody(bool lockY)
    {
        if (bodyRb == null) return;
        Vector3 pos = bodyRb.position;
        float minY = lockY ? lockedBodyY : float.NegativeInfinity, b = Mathf.Max(bodyHalfHeight, 0.5f);
        if (TryDetectFloorY(pos, b + 0.8f, pos.y + b + 0.5f, b + 0.8f + Mathf.Max(FloorDetectDistance, bodyHalfHeight + 2f), out float fy))
            minY = Mathf.Max(minY, fy + bodyHalfHeight + MinBodyGroundClearance);

        if (pos.y < minY) ClampAboveY(bodyRb, bodyRb.transform, minY);
        else if (lockY && !bodyRb.isKinematic && Mathf.Abs(bodyRb.linearVelocity.y) > 0.0001f)
            bodyRb.linearVelocity = new Vector3(bodyRb.linearVelocity.x, 0f, bodyRb.linearVelocity.z);
    }

    private void GuardHands()
    {
        float l = (LeftHand != null && !(phase != Phase.None && activeHand == LeftHand)) ? GuardHand(LeftHand, leftHandRb, leftHandCols) : float.NegativeInfinity;
        float r = (RightHand != null && !(phase != Phase.None && activeHand == RightHand)) ? GuardHand(RightHand, rightHandRb, rightHandCols) : float.NegativeInfinity;
        if (handFollow != null) handFollow.SetHandFloorHeights(l, r);
    }

    private float GuardHand(Transform hand, Rigidbody rb, Collider[] cols)
    {
        Vector3 pos = rb != null ? rb.position : hand.position;
        float off = GetBottomOffset(hand, cols), above = Mathf.Max(off, 0.3f) + 0.5f;
        if (!TryDetectFloorY(pos, above, pos.y + off + 0.4f, above + Mathf.Max(FloorDetectDistance, 1f), out float fy)) return float.NegativeInfinity;
        float minY = fy + off + MinHandGroundClearance;
        if (pos.y < minY) ClampAboveY(rb, hand, minY);
        return minY;
    }

    private static void ClampAboveY(Rigidbody rb, Transform tf, float minY)
    {
        if (rb != null)
        {
            rb.position = new Vector3(rb.position.x, minY, rb.position.z);
            if (!rb.isKinematic && rb.linearVelocity.y < 0f) rb.linearVelocity = new Vector3(rb.linearVelocity.x, 0f, rb.linearVelocity.z);
        }
        else if (tf != null) tf.position = new Vector3(tf.position.x, minY, tf.position.z);
    }

    private Vector3 GetBodyForward()
    {
        Vector3 fwd;
        if (handFollow != null) fwd = handFollow.CharacterForward;
        else fwd = (BodyToMove != null ? BodyToMove : transform).forward;
        fwd.y = 0f;
        return fwd.sqrMagnitude > 0.0001f ? fwd.normalized : Vector3.forward;
    }

    private void UpdateCrawlTarget()
    {
        Vector2 mouse = Input.mousePosition, delta = mouse - lastMousePos;
        lastMousePos = mouse;
        if (delta.sqrMagnitude < 1e-6f) { lastDragDir = Vector3.zero; return; }

        // Body-relative axes: mouse back = forward, mouse front = backward, mouse left/right = left/right
        Vector3 fwd = GetBodyForward();
        Vector3 right = new Vector3(fwd.z, 0f, -fwd.x);

        float scale = 0.01f * CrawlSensitivity;
        if (mainCam != null)
        {
            float span = mainCam.orthographic ? mainCam.orthographicSize * 2f
                : 2f * Mathf.Max(Vector3.Dot(stuckPos - mainCam.transform.position, mainCam.transform.forward), 0.5f) * Mathf.Tan(mainCam.fieldOfView * 0.5f * Mathf.Deg2Rad);
            scale = span / Mathf.Max(Screen.height, 1) * CrawlSensitivity;
        }
        Vector2 move = new Vector2((right.x * delta.x - fwd.x * delta.y) * scale, (right.z * delta.x - fwd.z * delta.y) * scale);
        lastDragDir = move.sqrMagnitude > 1e-8f ? new Vector3(move.x, 0f, move.y).normalized : Vector3.zero;

        Vector3 bp = BodyFallbackPos(), sh = ShoulderPos(false), wr = ik.GetWristPos(stuckPos, stuckRot);
        Vector2 shOff = new Vector2(sh.x - bp.x, sh.z - bp.z);
        Vector2 fromH = new Vector2(targetBodyXZ.x + shOff.x - wr.x, targetBodyXZ.z + shOff.y - wr.z);
        float curDist = fromH.magnitude;

        if (activeReach > safeHorizReach) activeReach = Mathf.Max(safeHorizReach, Mathf.Min(activeReach, curDist));
        float soft = activeReach * SoftEdgeStart;
        if (curDist > soft && curDist > 1e-4f)
        {
            Vector2 rad = fromH / curDist;
            float outDot = Vector2.Dot(move, rad);
            if (outDot > 0f) move += rad * (outDot * (-Mathf.Clamp01((curDist - soft) / Mathf.Max(activeReach - soft, 0.001f))));
        }

        targetBodyXZ.x += move.x; targetBodyXZ.z += move.y;
        Vector2 nextFromH = new Vector2(targetBodyXZ.x + shOff.x - wr.x, targetBodyXZ.z + shOff.y - wr.z);
        if (nextFromH.sqrMagnitude > activeReach * activeReach && nextFromH.sqrMagnitude > 1e-6f)
        {
            Vector2 c = nextFromH.normalized * activeReach;
            targetBodyXZ.x = wr.x + c.x - shOff.x; targetBodyXZ.z = wr.z + c.y - shOff.y;
        }
    }

    private void PullSpringXZ(float dt)
    {
        Vector3 p = bodyRb.position, v = bodyRb.linearVelocity, vXZ = new Vector3(v.x, 0f, v.z);
        Vector3 accel = new Vector3(targetBodyXZ.x - p.x, 0f, targetBodyXZ.z - p.z) * Mathf.Min(CrawlSpringStrength, 0.25f / (dt * dt))
                      - vXZ * Mathf.Min(CrawlSpringDamping, 0.8f / dt);
        if (vXZ.sqrMagnitude > MaxCrawlSpeed * MaxCrawlSpeed)
        {
            Vector3 dir = vXZ.normalized;
            float outA = Vector3.Dot(accel, dir);
            if (outA > 0f) accel -= dir * outA;
        }
        bodyRb.AddForce(Vector3.ClampMagnitude(accel, MaxBodyAcceleration), ForceMode.Acceleration);
    }

    private Vector3 StepBodyXZ(Vector3 cur, float dt)
    {
        float y = LockBodyYDuringCrawl ? lockedBodyY : cur.y;
        float t = CrawlSmoothTime > 0.0001f ? 1f - Mathf.Exp(-dt / CrawlSmoothTime) : 1f;
        Vector3 next = Vector3.MoveTowards(cur, Vector3.Lerp(cur, new Vector3(targetBodyXZ.x, y, targetBodyXZ.z), t), MaxCrawlSpeed * dt);
        next.y = y; return next;
    }

#if UNITY_EDITOR
    void OnDrawGizmos()
    {
        Gizmos.color = new Color(1f, 0.2f, 0.2f, 0.65f);
        if (LeftHand != null) Gizmos.DrawWireSphere(LeftHand.position, FloorDetectDistance);
        if (RightHand != null) Gizmos.DrawWireSphere(RightHand.position, FloorDetectDistance);

        // Direction gizmo: blue = body forward (mouse back), red = body right (mouse right)
        Vector3 origin = BodyFallbackPos();
        Vector3 fwd = GetBodyForward();
        Vector3 right = new Vector3(fwd.z, 0f, -fwd.x);
        DrawArrow(origin, fwd, 1.2f, Color.blue);
        DrawArrow(origin, right, 0.9f, Color.red);

        if (!Application.isPlaying || phase == Phase.None) return;

        if (phase == Phase.Lowering)
        {
            Gizmos.color = Color.cyan; Gizmos.DrawWireSphere(landTarget, 0.08f);
            if (activeHand != null) Gizmos.DrawLine(activeHand.position, landTarget);
            return;
        }
        Gizmos.color = Color.green; Gizmos.DrawSphere(stuckPos, 0.08f);
        ik.DrawGizmos(Color.cyan);
        if (lastDragDir.sqrMagnitude > 0.01f) DrawArrow(origin + Vector3.up * 0.1f, lastDragDir, 1.0f, Color.magenta);
        Vector3 tv = new Vector3(targetBodyXZ.x, origin.y, targetBodyXZ.z);
        Gizmos.color = Color.yellow; Gizmos.DrawLine(origin, tv); Gizmos.DrawWireSphere(tv, 0.08f);
    }

    private static void DrawArrow(Vector3 origin, Vector3 dir, float length, Color color)
    {
        Gizmos.color = color;
        Vector3 tip = origin + dir * length;
        Vector3 side = Vector3.Cross(Vector3.up, dir) * (length * 0.18f);
        Vector3 back = dir * (length * 0.22f);
        Gizmos.DrawLine(origin, tip);
        Gizmos.DrawLine(tip, tip - back + side);
        Gizmos.DrawLine(tip, tip - back - side);
    }
#endif
}

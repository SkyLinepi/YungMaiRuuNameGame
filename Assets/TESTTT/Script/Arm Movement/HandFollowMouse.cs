using System.Collections.Generic;
using UnityEngine;

public class HandFollowMouse : MonoBehaviour
{
    public static HandFollowMouse Instance;

    public enum CharacterForwardAxis { AutoFromShoulders, AnchorForward, AnchorRight, AnchorBack, AnchorLeft }

    private struct SavedJointLimits
    {
        public CharacterJoint joint;
        public SoftJointLimit lowTwist, highTwist, swing1, swing2;
    }

    [Header("Hands & Anchors")]
    [SerializeField] private Transform leftHand;
    [SerializeField] private Transform rightHand;
    public Transform Anchor;
    [SerializeField] private Transform leftAnchor;
    [SerializeField] private Transform rightAnchor;

    [Header("Hand Moving")]
    public float limitRange = 1.6f;
    public KeyCode ChangeHand = KeyCode.Tab;
    public float Speed = 10f;
    public float SmoothSpeed = 0.15f;
    public float deadzone = 0.03f;
    [Range(0.5f, 3f)] public float verticalLiftMultiplier = 1.6f;
    [Min(0f)] public float minRange = 0f;

    [Header("Forward Stretch (Giving a Hand)")]
    [Range(0f, 1f)] public float forwardStretchAlign = 0.7f;

    [Header("Grab Stretch & Power (Editable)")]
    [Tooltip("Max reach while holding an item (0 = auto use limitRange).")]
    [Min(0f)] public float grabLimitRange = 0f;
    [Min(0f)] public float grabSpeed = 22f;
    [Min(0.01f)] public float grabSmoothSpeed = 0.05f;
    [Min(1f)] public float grabFollowStiffness = 38f;
    [Min(1f)] public float grabMaxAcceleration = 130f;
    [Tooltip("Lower damping on UpperArm/LowerArm/Hand during grab so whole arm swings fast and strong.")]
    [Min(0f)] public float grabArmLinearDamping = 0.5f;
    [Min(0f)] public float grabArmAngularDamping = 1f;
    [Tooltip("Forward/down follow-through angle on the vertical throwing circle (0 = forward, 90 = overhead, 160 = behind head).")]
    public float grabArcMinAngle = -40f;
    [Tooltip("Wind-up angle behind the head on the vertical throwing circle.")]
    public float grabArcMaxAngle = 160f;
    [Tooltip("Temporarily unlocks arm CharacterJoint swing/twist limits while grabbing so arm can swing behind body.")]
    public bool unlockJointsOnGrab = true;

    [Header("Arm Arc Limits")]
    public CharacterForwardAxis forwardAxis = CharacterForwardAxis.AutoFromShoulders;
    public bool useArcLimits = true;
    [Range(0f, 180f)] public float maxOutwardYawAngle = 165f;
    [Range(0f, 180f)] public float maxInwardYawAngle = 60f;
    [Range(0f, 89f)] public float maxUpPitchAngle = 75f;
    [Range(0f, 89f)] public float maxDownPitchAngle = 35f;

    [Header("Body Isolation & Stabilization")]
    public bool isolateBodyFromArm = true;
    public bool lockAnchorXZ = true;
    public bool lockBodyRotation = true;
    public bool stabilizePhysicsArm = true;
    public bool enableJointProjection = true;
    public bool compensateArmGravity = true;
    public float followStiffness = 18f;
    public float maxAcceleration = 45f;
    public float armLinearDamping = 3f;
    public float armAngularDamping = 6f;

    private Camera mainCam;
    private Rigidbody leftRb, rightRb, anchorRb, activeRb;
    private Rigidbody[] leftArmBodies, rightArmBodies, activeArmBodies;
    private SavedJointLimits[] leftJoints, rightJoints, unlockedJoints;
    private Rigidbody[] dampedArmBodies;
    private float[] savedLinDamp, savedAngDamp;
    private Joint[] bodyJoints;
    private float[] baseMassScales;
    private Transform activeHand, activeAnchor;

    private Vector3 lastOffset, targetPos, prevHandPos;
    private Quaternion prevHandRot = Quaternion.identity;
    private float leftHeightOff, rightHeightOff, activeHeightOff, lastYaw;
    private float leftMinY = float.NegativeInfinity, rightMinY = float.NegativeInfinity;
    private bool isLeftHand, hasTarget, isCrawling, grabStretch, hasBaseConstraints, deferExitGrabPhysics;
    private RigidbodyConstraints baseConstraints;

    // Zero-GC rolling peak velocity buffer (~0.15s) for crisp throwing
    private const int VelBufferSize = 8;
    private const float PeakWindowSeconds = 0.15f;
    private readonly Vector3[] velBuf = new Vector3[VelBufferSize];
    private readonly Vector3[] angVelBuf = new Vector3[VelBufferSize];
    private readonly float[] timeBuf = new float[VelBufferSize];
    private int velBufIdx;

    public Transform LeftHand => leftHand;
    public Transform RightHand => rightHand;
    public Transform ActiveHand => activeHand;
    public Rigidbody ActiveHandRigidbody => activeRb;
    public Transform ActiveAnchor => activeAnchor;
    public Rigidbody[] ActiveArmBodies => activeArmBodies;
    public Rigidbody BodyRigidbody => anchorRb;
    public bool IsLeftHand => isLeftHand;
    public bool IsCrawling => isCrawling;
    public Vector3 CharacterForward => GetForward();
    public Vector3 HandVelocity => GetPeakVelocity(out _);
    public Vector3 HandAngularVelocity { get { GetPeakVelocity(out Vector3 ang); return ang; } }

    void Awake()
    {
        if (Instance != null && Instance != this) { Destroy(this); return; }
        Instance = this;
        mainCam = Camera.main;
        leftRb = leftHand != null ? leftHand.GetComponent<Rigidbody>() : null;
        rightRb = rightHand != null ? rightHand.GetComponent<Rigidbody>() : null;
        anchorRb = (Anchor != null ? Anchor : transform).GetComponentInParent<Rigidbody>();
        RefreshActive();
        
    }

    void OnDestroy() { ExitGrabPhysics(); if (Instance == this) Instance = null; }
    void OnDisable() { if (!deferExitGrabPhysics) ExitGrabPhysics(); }

    void Start()
    {
        if (mainCam == null) mainCam = Camera.main;
        if (leftHand != null) leftHeightOff = leftAnchor == null ? leftHand.position.y - GetAnchor(true).position.y : 0f;
        if (rightHand != null) rightHeightOff = rightAnchor == null ? rightHand.position.y - GetAnchor(false).position.y : 0f;
        if (anchorRb == null) anchorRb = (Anchor != null ? Anchor : transform).GetComponentInParent<Rigidbody>();

        var lChain = new List<Rigidbody>(4);
        var rChain = new List<Rigidbody>(4);
        var allJoints = new List<Joint>(8);
        var shJoints = new List<Joint>(2);

        TraceChain(leftRb, lChain, allJoints, shJoints);
        TraceChain(rightRb, rChain, allJoints, shJoints);
        leftArmBodies = lChain.ToArray();
        rightArmBodies = rChain.ToArray();
        leftJoints = CollectCharJoints(leftArmBodies);
        rightJoints = CollectCharJoints(rightArmBodies);

        ConfigureIsolation(shJoints);
        if (stabilizePhysicsArm) Stabilize(allJoints);
        RefreshActive();
    }

    private void TraceChain(Rigidbody handRb, List<Rigidbody> bodies, List<Joint> joints, List<Joint> shJoints)
    {
        Rigidbody cur = handRb;
        for (int i = 0; i < 16 && cur != null && cur != anchorRb && !bodies.Contains(cur); i++)
        {
            Joint j = cur.GetComponent<Joint>();
            if (j == null)
            {
                if (bodies.Count > 0) { if (anchorRb == null) anchorRb = cur; }
                else bodies.Add(cur);
                break;
            }
            bodies.Add(cur);
            if (!joints.Contains(j)) joints.Add(j);
            Rigidbody next = j.connectedBody;
            if (next == null) break;
            if ((anchorRb != null && next == anchorRb) || next.GetComponent<Joint>() == null)
            {
                if (anchorRb == null) anchorRb = next;
                if (!shJoints.Contains(j)) shJoints.Add(j);
                break;
            }
            cur = next;
        }
    }

    private static SavedJointLimits[] CollectCharJoints(Rigidbody[] bodies)
    {
        var list = new List<SavedJointLimits>(bodies.Length);
        for (int i = 0; i < bodies.Length; i++)
        {
            if (bodies[i] == null || !(bodies[i].GetComponent<Joint>() is CharacterJoint cj)) continue;
            list.Add(new SavedJointLimits
            {
                joint = cj, lowTwist = cj.lowTwistLimit, highTwist = cj.highTwistLimit,
                swing1 = cj.swing1Limit, swing2 = cj.swing2Limit
            });
        }
        return list.ToArray();
    }

    private void ConfigureIsolation(List<Joint> shJoints)
    {
        bodyJoints = shJoints.ToArray();
        baseMassScales = new float[bodyJoints.Length];
        for (int i = 0; i < bodyJoints.Length; i++)
        {
            if (bodyJoints[i] == null) continue;
            baseMassScales[i] = bodyJoints[i].connectedMassScale;
            if (isolateBodyFromArm) bodyJoints[i].connectedMassScale = 0f;
        }

        if (anchorRb == null || anchorRb == leftRb || anchorRb == rightRb) return;
        RigidbodyConstraints c = anchorRb.constraints;
        if (lockAnchorXZ) c |= RigidbodyConstraints.FreezePositionX | RigidbodyConstraints.FreezePositionZ;
        if (lockBodyRotation) c |= RigidbodyConstraints.FreezeRotation;
        anchorRb.constraints = baseConstraints = c;
        hasBaseConstraints = true;
    }

    private void Stabilize(List<Joint> allJoints)
    {
        Transform root = (Anchor != null ? Anchor : (leftHand != null ? leftHand : transform)).root;
        Collider[] cols = root.GetComponentsInChildren<Collider>();
        for (int i = 0; i < cols.Length; i++)
            for (int j = i + 1; j < cols.Length; j++)
                if (cols[i] != null && cols[j] != null) Physics.IgnoreCollision(cols[i], cols[j], true);

        SetupRb(anchorRb, false);
        SetupArmRbs(leftArmBodies);
        SetupArmRbs(rightArmBodies);

        if (!enableJointProjection) return;
        for (int i = 0; i < allJoints.Count; i++)
            if (allJoints[i] is CharacterJoint cj)
            { cj.enableProjection = true; cj.projectionDistance = 0.05f; cj.projectionAngle = 10f; }
    }

    private void SetupArmRbs(Rigidbody[] bodies)
    {
        if (bodies == null) return;
        for (int i = 0; i < bodies.Length; i++) SetupRb(bodies[i], true);
    }

    private void SetupRb(Rigidbody rb, bool isArm)
    {
        if (rb == null) return;
        rb.interpolation = RigidbodyInterpolation.Interpolate;
        rb.solverIterations = Mathf.Max(rb.solverIterations, 12);
        rb.solverVelocityIterations = Mathf.Max(rb.solverVelocityIterations, 6);
        if (!isArm) return;
        rb.linearDamping = Mathf.Max(rb.linearDamping, armLinearDamping);
        rb.angularDamping = Mathf.Max(rb.angularDamping, armAngularDamping);
    }

    private void RefreshActive()
    {
        activeHand = isLeftHand ? leftHand : rightHand;
        activeRb = isLeftHand ? leftRb : rightRb;
        activeAnchor = GetAnchor(isLeftHand);
        activeArmBodies = isLeftHand ? leftArmBodies : rightArmBodies;
        activeHeightOff = isLeftHand ? leftHeightOff : rightHeightOff;
        ResetVelocityBuffer();
    }

    private void ResetVelocityBuffer()
    {
        if (activeHand != null) { prevHandPos = activeHand.position; prevHandRot = activeHand.rotation; }
        for (int i = 0; i < VelBufferSize; i++) { velBuf[i] = angVelBuf[i] = Vector3.zero; timeBuf[i] = -10f; }
    }

    private void EnterGrabPhysics()
    {
        if (unlockJointsOnGrab && unlockedJoints == null)
        {
            SavedJointLimits[] list = isLeftHand ? leftJoints : rightJoints;
            if (list != null && list.Length > 0)
            {
                unlockedJoints = list;
                for (int i = 0; i < list.Length; i++)
                {
                    CharacterJoint cj = list[i].joint;
                    if (cj == null) continue;
                    SoftJointLimit low = cj.lowTwistLimit; low.limit = -177f; cj.lowTwistLimit = low;
                    SoftJointLimit high = cj.highTwistLimit; high.limit = 177f; cj.highTwistLimit = high;
                    SoftJointLimit s1 = cj.swing1Limit; s1.limit = 177f; cj.swing1Limit = s1;
                    SoftJointLimit s2 = cj.swing2Limit; s2.limit = 177f; cj.swing2Limit = s2;
                }
            }
        }

        if (dampedArmBodies == null && activeArmBodies != null && activeArmBodies.Length > 0)
        {
            int n = activeArmBodies.Length;
            dampedArmBodies = activeArmBodies;
            if (savedLinDamp == null || savedLinDamp.Length < n)
            {
                savedLinDamp = new float[n];
                savedAngDamp = new float[n];
            }
            for (int i = 0; i < n; i++)
            {
                Rigidbody a = dampedArmBodies[i];
                if (a == null) continue;
                savedLinDamp[i] = a.linearDamping;
                savedAngDamp[i] = a.angularDamping;
                a.linearDamping = Mathf.Min(a.linearDamping, grabArmLinearDamping);
                a.angularDamping = Mathf.Min(a.angularDamping, grabArmAngularDamping);
            }
        }
    }

    private void ExitGrabPhysics()
    {
        if (unlockedJoints != null)
        {
            for (int i = 0; i < unlockedJoints.Length; i++)
            {
                CharacterJoint cj = unlockedJoints[i].joint;
                if (cj == null) continue;
                cj.lowTwistLimit = unlockedJoints[i].lowTwist;
                cj.highTwistLimit = unlockedJoints[i].highTwist;
                cj.swing1Limit = unlockedJoints[i].swing1;
                cj.swing2Limit = unlockedJoints[i].swing2;
            }
            unlockedJoints = null;
        }

        if (dampedArmBodies != null)
        {
            for (int i = 0; i < dampedArmBodies.Length; i++)
            {
                Rigidbody a = dampedArmBodies[i];
                if (a == null) continue;
                a.linearDamping = savedLinDamp[i];
                a.angularDamping = savedAngDamp[i];
            }
            dampedArmBodies = null;
        }
    }

    public void SetActiveHand(bool useLeft)
    {
        if (isLeftHand == useLeft && activeHand != null) return;
        ExitGrabPhysics();
        isLeftHand = useLeft; hasTarget = false; lastYaw = 0f;
        RefreshActive();
    }

    public void ToggleHand() => SetActiveHand(!isLeftHand);
    public void SetCrawling(bool crawling) => SetCrawlMode(crawling, crawling, crawling);
    public void SetHandFloorHeights(float lMin, float rMin) { leftMinY = lMin; rightMinY = rMin; }

    public void SetGrabStretch(bool active)
    {
        if (grabStretch == active) return;
        grabStretch = active;
        if (active) { EnterGrabPhysics(); ResetVelocityBuffer(); }
        else ExitGrabPhysics();
    }

    public void SetThrowWhipPause(bool active) => deferExitGrabPhysics = active;

    public void SetCrawlMode(bool pauseHand, bool unlockXZ, bool lockY)
    {
        isCrawling = pauseHand;
        hasTarget = false;
        if (pauseHand) { deferExitGrabPhysics = false; ExitGrabPhysics(); }

        if (bodyJoints != null)
            for (int i = 0; i < bodyJoints.Length; i++)
                if (bodyJoints[i] != null)
                    bodyJoints[i].connectedMassScale = (pauseHand || isolateBodyFromArm) ? 0f : baseMassScales[i];

        if (anchorRb == null || anchorRb == leftRb || anchorRb == rightRb) return;
        if (!hasBaseConstraints) { baseConstraints = anchorRb.constraints; hasBaseConstraints = true; }

        if (!pauseHand && !unlockXZ && !lockY)
        {
            if (!anchorRb.isKinematic) anchorRb.linearVelocity = new Vector3(0f, anchorRb.linearVelocity.y, 0f);
            anchorRb.constraints = baseConstraints;
            return;
        }

        RigidbodyConstraints c = baseConstraints;
        if (unlockXZ) c &= ~(RigidbodyConstraints.FreezePositionX | RigidbodyConstraints.FreezePositionZ);
        if (lockY)
        {
            c |= RigidbodyConstraints.FreezePositionY;
            if (!anchorRb.isKinematic) anchorRb.linearVelocity = new Vector3(anchorRb.linearVelocity.x, 0f, anchorRb.linearVelocity.z);
        }
        anchorRb.constraints = c;
    }

    void Update()
    {
        if (isCrawling) return;
        if (!grabStretch && Input.GetKeyDown(ChangeHand)) ToggleHand();
        UpdateTarget();
    }

    void LateUpdate()
    {
        if (isCrawling || activeHand == null || activeRb != null || !hasTarget) return;
        activeHand.position = StepPos(activeHand.position, targetPos, Time.deltaTime);
        RecordVelocity(activeHand.position, activeHand.rotation, Time.deltaTime);
    }

    void FixedUpdate()
    {
        if (isCrawling || activeHand == null || activeRb == null || !hasTarget) return;
        if (activeRb.isKinematic)
        {
            Vector3 next = StepPos(activeRb.position, targetPos, Time.fixedDeltaTime);
            activeRb.MovePosition(next);
            RecordVelocity(next, activeRb.rotation, Time.fixedDeltaTime);
        }
        else
        {
            MovePhysics(activeRb, targetPos, Time.fixedDeltaTime);
            RecordVelocity(activeRb.position, activeRb.rotation, Time.fixedDeltaTime);
        }
    }

    private void UpdateTarget()
    {
        if (activeHand == null || mainCam == null) return;
        Vector3 aPos = activeAnchor.position + Vector3.up * activeHeightOff;

        // While grabbing: pure vertical circular throw arc driven by Mouse Y (down = wind behind head, up = whip forward)
        if (grabStretch)
        {
            Vector3 fwd = GetForward();
            float y01 = Mathf.Clamp01(Input.mousePosition.y / Mathf.Max(Screen.height, 1));
            float rad = Mathf.Lerp(grabArcMaxAngle, grabArcMinAngle, y01) * Mathf.Deg2Rad;
            float reach = grabLimitRange > 0f ? grabLimitRange : limitRange;
            targetPos = aPos + (fwd * Mathf.Cos(rad) + Vector3.up * Mathf.Sin(rad)) * reach;
            float gMinY = isLeftHand ? leftMinY : rightMinY;
            if (targetPos.y < gMinY) targetPos.y = gMinY;
            hasTarget = true;
            return;
        }

        Plane plane = new Plane(-mainCam.transform.forward, aPos);
        Ray ray = mainCam.ScreenPointToRay(Input.mousePosition);
        if (plane.Raycast(ray, out float dist))
        {
            Vector3 raw = ray.GetPoint(dist) - aPos;
            if (!hasTarget || (raw - lastOffset).sqrMagnitude > deadzone * deadzone) { lastOffset = raw; hasTarget = true; }
        }
        if (!hasTarget) return;
        targetPos = aPos + ClampToArc(lastOffset, isLeftHand);
        float minY = isLeftHand ? leftMinY : rightMinY;
        if (targetPos.y < minY) targetPos.y = minY;
    }

    private Vector3 ClampToArc(Vector3 raw, bool left)
    {
        Vector3 fwd = GetForward();
        Vector3 right = new Vector3(fwd.z, 0f, -fwd.x);

        float effMin = Mathf.Clamp(minRange, 0f, limitRange);
        float baseReach = raw.sqrMagnitude > 1e-6f ? Mathf.Clamp(raw.magnitude, effMin, limitRange) : effMin;

        // Flip vertical aim so hand rotZ moves in the same direction as BodyRotateSystem rotZ
        Vector3 aim = new Vector3(raw.x, -raw.y * verticalLiftMultiplier, raw.z);
        Vector3 dir = aim.sqrMagnitude > 1e-6f ? aim.normalized : fwd;

        // Moving mouse forward/up stretches arm straight out in front (like offering a hand)
        float stretchT = Mathf.SmoothStep(0f, 1f, Mathf.Clamp01(Input.mousePosition.y / Mathf.Max(Screen.height, 1)));
        float reach = Mathf.Lerp(baseReach, limitRange, stretchT);
        float align = stretchT * forwardStretchAlign;
        if (align > 0.001f)
        {
            Vector3 forwardGoal = new Vector3(fwd.x, dir.y * 0.45f, fwd.z);
            if (forwardGoal.sqrMagnitude > 1e-5f) dir = Vector3.Slerp(dir, forwardGoal.normalized, align);
        }

        if (!useArcLimits) return dir * reach;

        float lf = dir.x * fwd.x + dir.z * fwd.z;
        float lr = dir.x * right.x + dir.z * right.z;
        float hl = Mathf.Sqrt(lf * lf + lr * lr);
        float yaw = hl > 0.001f ? (lastYaw = Mathf.Atan2(lr, lf) * Mathf.Rad2Deg) : lastYaw;
        float pitch = Mathf.Atan2(dir.y, hl) * Mathf.Rad2Deg;

        float minYaw = left ? -maxOutwardYawAngle : -maxInwardYawAngle;
        float maxYaw = left ? maxInwardYawAngle : maxOutwardYawAngle;
        float cYaw = ClampArc(yaw, minYaw, maxYaw);
        float cPitch = Mathf.Clamp(pitch, -maxDownPitchAngle, maxUpPitchAngle);
        return (cYaw == yaw && cPitch == pitch) ? dir * reach : DirFromAngles(cYaw, cPitch, fwd, right) * reach;
    }

    private static float ClampArc(float a, float min, float max) =>
        (max - min >= 360f || (a >= min && a <= max)) ? a :
        (Mathf.Abs(Mathf.DeltaAngle(a, min)) < Mathf.Abs(Mathf.DeltaAngle(a, max)) ? min : max);

    private static Vector3 DirFromAngles(float yaw, float pitch, Vector3 fwd, Vector3 right)
    {
        float yr = yaw * Mathf.Deg2Rad, pr = pitch * Mathf.Deg2Rad, cp = Mathf.Cos(pr);
        Vector3 h = fwd * Mathf.Cos(yr) + right * Mathf.Sin(yr);
        return new Vector3(h.x * cp, Mathf.Sin(pr), h.z * cp);
    }

    private Vector3 GetForward()
    {
        Transform m = Anchor != null ? Anchor : transform;
        Vector3 d = m.forward;
        if (forwardAxis == CharacterForwardAxis.AutoFromShoulders && leftAnchor != null && rightAnchor != null)
        {
            Vector3 lr = rightAnchor.position - leftAnchor.position; lr.y = 0f;
            if (lr.sqrMagnitude > 0.0001f) return new Vector3(-lr.z, 0f, lr.x).normalized;
        }
        else if (forwardAxis == CharacterForwardAxis.AnchorRight) d = m.right;
        else if (forwardAxis == CharacterForwardAxis.AnchorBack) d = -m.forward;
        else if (forwardAxis == CharacterForwardAxis.AnchorLeft) d = -m.right;

        d.y = 0f;
        return d.sqrMagnitude > 0.0001f ? d.normalized : Vector3.forward;
    }

    private void MovePhysics(Rigidbody rb, Vector3 target, float dt)
    {
        float spd = grabStretch ? grabSpeed : Speed;
        float smooth = grabStretch ? grabSmoothSpeed : SmoothSpeed;
        float stiff = grabStretch ? grabFollowStiffness : followStiffness;
        float maxAcc = grabStretch ? grabMaxAcceleration : maxAcceleration;
        float minY = isLeftHand ? leftMinY : rightMinY;
        Vector3 antiGrav = -Physics.gravity;

        // While grabbing, drive Hand + LowerArm + UpperArm together along the throw arc for strong whip power
        if (grabStretch && activeArmBodies != null && activeArmBodies.Length > 1)
        {
            Vector3 shoulder = activeAnchor.position + Vector3.up * activeHeightOff;
            int n = activeArmBodies.Length;
            for (int i = 0; i < n; i++)
            {
                Rigidbody a = activeArmBodies[i];
                if (a == null || a.isKinematic) continue;
                float frac = (float)(n - i) / n;
                ApplyVelocityForce(a, Vector3.Lerp(shoulder, target, frac), spd * frac, smooth, stiff, maxAcc, minY, dt, antiGrav);
            }
            return;
        }

        ApplyVelocityForce(rb, target, spd, smooth, stiff, maxAcc, minY, dt, antiGrav);

        if (!compensateArmGravity || activeArmBodies == null) return;
        for (int i = 0; i < activeArmBodies.Length; i++)
        {
            Rigidbody a = activeArmBodies[i];
            if (a != null && a != rb && a.useGravity && !a.isKinematic) a.AddForce(antiGrav, ForceMode.Acceleration);
        }
    }

    private static void ApplyVelocityForce(Rigidbody rb, Vector3 target, float spd, float smooth, float stiff, float maxAcc, float minY, float dt, Vector3 antiGrav)
    {
        Vector3 desired = Vector3.ClampMagnitude((target - rb.position) / Mathf.Max(smooth, 0.04f), spd > 0f ? spd : 20f);
        if (rb.position.y <= minY + 0.01f && desired.y < 0f) desired.y = 0f;

        Vector3 accel = Vector3.ClampMagnitude((desired - rb.linearVelocity) * Mathf.Min(stiff, 0.5f / dt), maxAcc);
        if (rb.useGravity) accel += antiGrav;
        rb.AddForce(accel, ForceMode.Acceleration);
    }

    private void RecordVelocity(Vector3 pos, Quaternion rot, float dt)
    {
        if (dt <= 1e-5f) return;
        Vector3 v = (pos - prevHandPos) / dt;
        prevHandPos = pos;

        Vector3 w = Vector3.zero;
        (rot * Quaternion.Inverse(prevHandRot)).ToAngleAxis(out float deg, out Vector3 axis);
        if (deg > 180f) deg -= 360f;
        if (Mathf.Abs(deg) > 0.01f && axis.sqrMagnitude > 1e-6f && !float.IsNaN(axis.x))
            w = axis.normalized * (deg * Mathf.Deg2Rad / dt);
        prevHandRot = rot;

        velBuf[velBufIdx] = v;
        angVelBuf[velBufIdx] = w;
        timeBuf[velBufIdx] = Time.unscaledTime;
        velBufIdx = (velBufIdx + 1) % VelBufferSize;
    }

    private Vector3 GetPeakVelocity(out Vector3 bestAng)
    {
        float cutoff = Time.unscaledTime - PeakWindowSeconds;
        Vector3 best = (activeRb != null && !activeRb.isKinematic) ? activeRb.linearVelocity : Vector3.zero;
        bestAng = (activeRb != null && !activeRb.isKinematic) ? activeRb.angularVelocity : Vector3.zero;
        float bestSqr = best.sqrMagnitude;

        for (int i = 0; i < VelBufferSize; i++)
        {
            if (timeBuf[i] < cutoff) continue;
            float sqr = velBuf[i].sqrMagnitude;
            if (sqr > bestSqr) { bestSqr = sqr; best = velBuf[i]; bestAng = angVelBuf[i]; }
        }
        return best;
    }

    private Vector3 StepPos(Vector3 cur, Vector3 target, float dt)
    {
        float smooth = grabStretch ? grabSmoothSpeed : SmoothSpeed;
        float spd = grabStretch ? grabSpeed : Speed;
        Vector3 next = Vector3.Lerp(cur, target, smooth > 0.0001f ? 1f - Mathf.Exp(-dt / smooth) : 1f);
        return spd > 0f ? Vector3.MoveTowards(cur, next, spd * dt) : next;
    }

    private Transform GetAnchor(bool left) =>
        (left && leftAnchor != null) ? leftAnchor : ((!left && rightAnchor != null) ? rightAnchor : (Anchor != null ? Anchor : transform));

    private Vector3 GetAnchorPos(bool left) =>
        GetAnchor(left).position + Vector3.up * (left ? leftHeightOff : rightHeightOff);

#if UNITY_EDITOR
    void OnDrawGizmos()
    {
        Transform la = GetAnchor(true), ra = GetAnchor(false);
        Vector3 lp = GetAnchorPos(true), rp = GetAnchorPos(false);
        Color lc = isLeftHand ? Color.red : new Color(1f, 0.5f, 0.5f, 0.35f);
        Color rc = !isLeftHand ? Color.cyan : new Color(0.5f, 1f, 1f, 0.35f);

        if (useArcLimits)
        {
            Vector3 fwd = GetForward(), right = new Vector3(fwd.z, 0f, -fwd.x);
            if (ra != la) { DrawArcGizmo(lp, true, lc, fwd, right); DrawArcGizmo(rp, false, rc, fwd, right); }
            else DrawArcGizmo(isLeftHand ? lp : rp, isLeftHand, isLeftHand ? lc : rc, fwd, right);
            Gizmos.color = Color.yellow;
            Gizmos.DrawRay((Anchor != null ? Anchor : transform).position, fwd * (limitRange * 0.6f));
        }
        else
        {
            Gizmos.color = lc; Gizmos.DrawWireSphere(lp, limitRange);
            if (ra != la) { Gizmos.color = rc; Gizmos.DrawWireSphere(rp, limitRange); }
        }

        if (Application.isPlaying && grabStretch)
        {
            Vector3 o = GetAnchorPos(isLeftHand), f = GetForward();
            float r = grabLimitRange > 0f ? grabLimitRange : limitRange;
            Gizmos.color = Color.magenta;
            Vector3 prev = o + (f * Mathf.Cos(grabArcMinAngle * Mathf.Deg2Rad) + Vector3.up * Mathf.Sin(grabArcMinAngle * Mathf.Deg2Rad)) * r;
            for (int i = 1; i <= 24; i++)
            {
                float rad = Mathf.Lerp(grabArcMinAngle, grabArcMaxAngle, i / 24f) * Mathf.Deg2Rad;
                Vector3 next = o + (f * Mathf.Cos(rad) + Vector3.up * Mathf.Sin(rad)) * r;
                Gizmos.DrawLine(prev, next); prev = next;
            }
        }

        if (Application.isPlaying && hasTarget)
        {
            Gizmos.color = Color.green; Gizmos.DrawSphere(targetPos, 0.08f);
            Gizmos.DrawLine(GetAnchorPos(isLeftHand), targetPos);
        }
    }

    private void DrawArcGizmo(Vector3 o, bool left, Color c, Vector3 fwd, Vector3 right)
    {
        float y0 = left ? -maxOutwardYawAngle : -maxInwardYawAngle;
        float y1 = left ? maxInwardYawAngle : maxOutwardYawAngle;
        float p0 = -maxDownPitchAngle, p1 = maxUpPitchAngle;
        Gizmos.color = c;
        DrawArc(o, y0, y1, 0f, 0f, true, limitRange, fwd, right, 24);
        DrawArc(o, y0, y1, p1, p1, true, limitRange, fwd, right, 20);
        DrawArc(o, y0, y1, p0, p0, true, limitRange, fwd, right, 20);
        DrawArc(o, 0f, 0f, p0, p1, false, limitRange, fwd, right, 16);
        DrawArc(o, y0, y0, p0, p1, false, limitRange, fwd, right, 16);
        DrawArc(o, y1, y1, p0, p1, false, limitRange, fwd, right, 16);
        Gizmos.color = new Color(c.r, c.g, c.b, c.a * 0.6f);
        Gizmos.DrawLine(o, o + DirFromAngles(y0, 0f, fwd, right) * limitRange);
        Gizmos.DrawLine(o, o + DirFromAngles(y1, 0f, fwd, right) * limitRange);
        Gizmos.DrawLine(o, o + DirFromAngles(0f, p1, fwd, right) * limitRange);
        Gizmos.DrawLine(o, o + DirFromAngles(0f, p0, fwd, right) * limitRange);
        if (minRange > 0.01f) DrawArc(o, y0, y1, 0f, 0f, true, Mathf.Min(minRange, limitRange), fwd, right, 16);
    }

    private static void DrawArc(Vector3 o, float yA, float yB, float pA, float pB, bool yaw, float r, Vector3 f, Vector3 rt, int seg)
    {
        Vector3 prev = o + DirFromAngles(yA, pA, f, rt) * r;
        for (int i = 1; i <= seg; i++)
        {
            float t = i / (float)seg;
            Vector3 next = o + DirFromAngles(yaw ? Mathf.Lerp(yA, yB, t) : yA, yaw ? pA : Mathf.Lerp(pA, pB, t), f, rt) * r;
            Gizmos.DrawLine(prev, next); prev = next;
        }
    }
#endif
}

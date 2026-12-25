using UnityEngine;

public class BodyRotateSystem : MonoBehaviour
{
    public static BodyRotateSystem Instance { get; private set; }

    [Header("Target Body")]
    public Transform Body;

    [Header("Mouse Rotation")]
    [Tooltip("Horizontal left/right body turn speed (slower for smooth control).")]
    [Min(0.05f)] public float sensitivityX = 1.2f;
    [Tooltip("Vertical up/down body tilt speed (Z axis).")]
    [Min(0.05f)] public float sensitivityY = 2.5f;
    [Min(0f)] public float smoothTime = 0.14f;
    public float minZ = -60f;
    public float maxZ = 80f;

    [Header("Post-Crawl Recovery")]
    [Tooltip("How smoothly rotZ returns to 0 after crawling finishes.")]
    [Min(0.1f)] public float recoverZSpeed = 2.5f;

    private Transform target;
    private Rigidbody bodyRb;
    private float targetYaw, targetPitch, currentYaw, currentPitch;
    private bool recoveringZ;

    private Transform Target => target != null ? target : (Body != null ? Body : transform);

    void Awake() { if (Instance != null && Instance != this) { Destroy(this); return; } Instance = this; }
    void OnDestroy() { if (Instance == this) Instance = null; }
    void Start() { ResolveTarget(); SyncAngles(); }
    void OnEnable() { ResolveTarget(); SyncAngles(); }

    public void RequestRecoverZ() => recoveringZ = true;

    void Update()
    {
        if (IsCrawling()) return;

        float dt = Time.deltaTime;
        float mx = Input.GetAxisRaw("Mouse X") * sensitivityX;
        float my = Input.GetAxisRaw("Mouse Y") * sensitivityY;

        targetYaw += mx;

        if (Mathf.Abs(my) > 0.05f)
        {
            recoveringZ = false;
            targetPitch = Mathf.Clamp(targetPitch - my, minZ, maxZ);
        }
        else if (recoveringZ)
        {
            targetPitch = Mathf.Lerp(targetPitch, 0f, 1f - Mathf.Exp(-recoverZSpeed * dt));
            if (Mathf.Abs(targetPitch) < 0.05f && Mathf.Abs(currentPitch) < 0.05f)
            {
                targetPitch = currentPitch = 0f;
                recoveringZ = false;
            }
        }

        if (bodyRb != null) return;
        StepAngles(dt);
        Target.rotation = Quaternion.Euler(0f, currentYaw, currentPitch);
    }

    void FixedUpdate()
    {
        if (bodyRb == null || IsCrawling()) return;

        // Unlock Y/Z rotation, keep X rotation locked, and lock XZ position so tilting never slides body on floor
        const RigidbodyConstraints unlockRot = RigidbodyConstraints.FreezeRotationY | RigidbodyConstraints.FreezeRotationZ;
        const RigidbodyConstraints lockXZ = RigidbodyConstraints.FreezePositionX | RigidbodyConstraints.FreezePositionZ;
        RigidbodyConstraints c = (bodyRb.constraints & ~unlockRot) | lockXZ;
        if (bodyRb.constraints != c) bodyRb.constraints = c;

        if (!bodyRb.isKinematic)
        {
            Vector3 v = bodyRb.linearVelocity;
            if (v.x != 0f || v.z != 0f) bodyRb.linearVelocity = new Vector3(0f, v.y, 0f);
        }

        StepAngles(Time.fixedDeltaTime);
        bodyRb.MoveRotation(Quaternion.Euler(0f, currentYaw, currentPitch));
    }

    private void ResolveTarget()
    {
        if (Body == null && HandFollowMouse.Instance != null) Body = HandFollowMouse.Instance.Anchor;
        target = Body != null ? Body : transform;
        bodyRb = target.GetComponentInParent<Rigidbody>();
        if (bodyRb != null) target = bodyRb.transform;
    }

    private void SyncAngles()
    {
        Vector3 e = Target.eulerAngles;
        targetYaw = currentYaw = e.y;
        targetPitch = currentPitch = Mathf.Clamp(Mathf.DeltaAngle(0f, e.z), minZ, maxZ);
    }

    private void StepAngles(float dt)
    {
        float t = smoothTime > 0.0001f ? 1f - Mathf.Exp(-dt / smoothTime) : 1f;
        currentYaw = Mathf.LerpAngle(currentYaw, targetYaw, t);
        currentPitch = Mathf.Lerp(currentPitch, targetPitch, t);
    }

    private static bool IsCrawling() => CrawlSystem.Instance != null && CrawlSystem.Instance.IsCrawling;

    public Vector3 GetForwardVector() => Target.forward;
    public Vector3 GetRightVector() => Target.right;
    public Vector3 GetUpVector() => Target.up;
    public Quaternion GetRotation() => Target.rotation;
}

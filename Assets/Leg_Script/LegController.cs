using UnityEngine;
using Unity.Netcode;

// F kicks nearby rigidbodies. Walking remains controlled by the Animator.
[DefaultExecutionOrder(10000)]
[RequireComponent(typeof(NetworkCharacter))]
public class LegController : NetworkBehaviour
{
    public float moveSpeed = 1.5f, runSpeed = 2f, rotationSpeed = 8f;
    public float jumpSpeed = 4f;
    public Transform groundCheck;
    public float groundRadius = 0.15f;
    public LayerMask groundMask = ~0;
    public bool IsRunning { get; private set; }
    Rigidbody rb;
    Animator animator;
    Collider body;
    Vector3 movements;
    bool jumpRequested;
    NetworkCharacter networkCharacter;

    public Transform rightHip, rightKnee, kickOrigin;
    public KeyCode kickKey = KeyCode.F;
    public float duration = 0.55f, hipAngle = 45f, kneeAngle = 25f;
    public float hipSign = 1f, kneeSign = -1f;
    public float reach = 0.9f, radius = 0.4f, height = 0.35f, kickForce = 4f;
    public LayerMask kickable = ~0;
    public bool testKickOnStart = false;
    public KeyCode testKey = KeyCode.T;
    float elapsed = -1f;
    bool hit, applied;
    Quaternion hipBase, kneeBase;
    void Awake() 
    { 
        networkCharacter = GetComponent<NetworkCharacter>();
        rb = GetComponentInParent<Rigidbody>();
        animator = GetComponent<Animator>();
        body = GetComponent<Collider>();
        if (!body) body = GetComponentInChildren<Collider>();
        rb.freezeRotation = true; 
    }
    void Start() { if (testKickOnStart) BeginKick(); }
    void BeginKick()
    {
        if (elapsed >= 0f) return;
        elapsed = 0f; hit = false;
        Debug.Log("Kick started. Hip: " + (rightHip ? rightHip.name : "not assigned"), this);
    }
    
    void Update()
    {
        if(!networkCharacter.IsMine) return;

        Movement();
        Restore();
        if (Input.GetKeyDown(kickKey)) BeginKick();
        if (Input.GetKeyDown(testKey)) { Debug.Log("Testing kick detection", this); KickObject(); }
        if (elapsed >= 0f) elapsed += Time.deltaTime;
        if (elapsed >= Mathf.Max(0.1f, duration)) elapsed = -1f;
    }
    void Movement()
    {
        float h = Input.GetAxisRaw("Horizontal"), v = Input.GetAxisRaw("Vertical");
        movements = new Vector3(h + v, 0f, v - h).normalized;
        IsRunning = movements.sqrMagnitude > 0.01f && Input.GetKey(KeyCode.LeftShift);
        if (animator) animator.SetBool("isWalking", movements.sqrMagnitude > 0.01f);
        if (Input.GetKeyDown(KeyCode.Space)) jumpRequested = true;
    }

    bool Grounded()
    {
        Vector3 p = groundCheck ? groundCheck.position : body ? new Vector3(body.bounds.center.x, body.bounds.min.y + 0.03f, body.bounds.center.z) : transform.position;
        float r = Mathf.Max(0.02f, groundRadius);
        foreach (Collider c in Physics.OverlapSphere(p, r, groundMask, QueryTriggerInteraction.Ignore))
        {
            if (c.attachedRigidbody == rb || c.transform.IsChildOf(transform)) continue;
            Vector3 closest = c.ClosestPoint(p);
            if (closest.y <= p.y + 0.01f) return true;
        }
        return false;
    }
    void FixedUpdate()
    {
        if(!networkCharacter.IsMine) return;

        Vector3 velocity = movements * (IsRunning ? runSpeed : moveSpeed);
        float y = rb.linearVelocity.y;
        if (jumpRequested && Grounded()) y = jumpSpeed;
        jumpRequested = false;
        rb.linearVelocity = new Vector3(velocity.x, y, velocity.z);
        if (movements.sqrMagnitude > 0.01f)
            rb.MoveRotation(Quaternion.Slerp(rb.rotation, Quaternion.LookRotation(movements), rotationSpeed * Time.fixedDeltaTime));
    }
    void OnDrawGizmosSelected()
    {
        if (groundCheck) 
        { 
            Gizmos.color = Color.green; Gizmos.DrawWireSphere(groundCheck.position, groundRadius); 
        }
        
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
    Vector3 Center() => (kickOrigin ? kickOrigin.position : transform.position + Vector3.up * height) + transform.forward * reach;
    
    void KickObject()
    {
        Vector3 center = Center();
        Collider[] cols = Physics.OverlapSphere(center, radius, kickable, QueryTriggerInteraction.Ignore);
        Rigidbody best = null; float dist = float.PositiveInfinity;
        foreach (Collider c in cols)
        {
            Rigidbody r = c.attachedRigidbody;
            if (!r || r == rb || r.isKinematic || c.transform.IsChildOf(transform)) continue;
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
}

using UnityEngine;

[RequireComponent(typeof(Rigidbody))]
public class Movement : MonoBehaviour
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
    void Awake()
    {
        rb = GetComponent<Rigidbody>();
        animator = GetComponent<Animator>();
        body = GetComponent<Collider>();
        if (!body) body = GetComponentInChildren<Collider>();
        rb.freezeRotation = true;
    }
    void Update()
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
        if (groundCheck) { Gizmos.color = Color.green; Gizmos.DrawWireSphere(groundCheck.position, groundRadius); }
    }
}

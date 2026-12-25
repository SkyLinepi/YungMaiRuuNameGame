using UnityEngine;
using System.Collections;

public class KickSystem : MonoBehaviour
{
    [Header ("General")]
    [Min(0)] public float cooldown = 0.4f;
    public Collider Kick_Leg;
    public bool IsKicking;
    private Animator _anim;
    [Header ("Object  On Kicked")]
    public float Kick_force = 5f;
    public float Kick_upwardForce = 1f;
    public LayerMask Kick_Layer;

    void Start()
    {
        _anim = GetComponent<Animator>();
    }
    void Update()
    {
        if (Input.GetKeyDown(KeyCode.Space) && !IsKicking)
        {
            _anim.SetTrigger("Kick");
            IsKicking = true;
            StartCoroutine(KickRoutine());
        }
    }
    IEnumerator KickRoutine()
    {
        yield return new WaitForSeconds(cooldown);
        IsKicking = false;
        yield break;
    }
    void OnCollisionEnter(Collision collision)
    {
        if (!IsKicking) return;
        if (collision.transform.root == transform.root) return;

        if ((Kick_Layer.value & (1 << collision.gameObject.layer)) != 0)
        {
            Rigidbody rb = collision.rigidbody;
            if (rb != null)
            {
                Vector3 force = transform.forward * Kick_force + transform.up * Kick_upwardForce;
                rb.AddForce(force, ForceMode.Impulse);
            }
        }
    }
 
    
   
}

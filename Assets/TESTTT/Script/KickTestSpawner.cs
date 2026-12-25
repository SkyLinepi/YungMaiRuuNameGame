using UnityEngine;

// Attach to the player. Press B to spawn a physics test cube in front.
public class KickTestSpawner : MonoBehaviour
{
    public KeyCode spawnKey = KeyCode.B;
    public float distance = 1.2f;
    public float size = 0.45f;
    public float mass = 1f;
    public Material testMaterial;
    public bool spawnOnStart = true;
    GameObject last;
    void Start() { if (spawnOnStart) Spawn(); }
    void Update() { if (Input.GetKeyDown(spawnKey)) Spawn(); }
    void Spawn()
    {
        if (last) Destroy(last);
        last = GameObject.CreatePrimitive(PrimitiveType.Cube);
        last.name = "KickTestCube";
        last.transform.localScale = Vector3.one * Mathf.Max(0.1f, size);
        Vector3 pos = transform.position + transform.forward * distance;
        Collider body = GetComponent<Collider>();
        if (!body) body = GetComponentInChildren<Collider>();
        pos.y = body ? body.bounds.min.y + size * 0.5f + 0.08f : transform.position.y + 0.3f;
        last.transform.position = pos;
        if (testMaterial) last.GetComponent<Renderer>().sharedMaterial = testMaterial;
        Rigidbody rb = last.AddComponent<Rigidbody>();
        rb.mass = Mathf.Max(0.01f, mass);
        rb.isKinematic = false;
        rb.useGravity = true;
        Debug.Log("Spawned KickTestCube. Press F to kick.", this);
    }
}

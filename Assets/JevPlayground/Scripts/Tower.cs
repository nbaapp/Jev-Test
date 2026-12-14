using UnityEngine;

namespace JevPlayground
{
    /// <summary>Fires a projectile at the player on a timer, with a little random scatter.</summary>
    public class Tower : MonoBehaviour
    {
        public string displayName = "tower";
        public TowerDirector director;
        [Tooltip("Where projectiles spawn. Should sit outside the tower's collider.")]
        public Transform muzzle;

        float nextShotTime;

        /// <summary>Seconds until this tower fires again (0 if towers are off).</summary>
        public float NextShotIn => director != null && director.towersActive ? Mathf.Max(0f, nextShotTime - Time.time) : 0f;

        void OnEnable()
        {
            if (director != null) director.Register(this);
            // Stagger towers so they don't fire in lockstep.
            nextShotTime = Time.time + Random.Range(0.5f, 1.5f);
        }

        void OnDisable()
        {
            if (director != null) director.Unregister(this);
        }

        void Update()
        {
            if (director == null || director.player == null || !director.towersActive) return;

            float interval = 1f / Mathf.Max(0.01f, director.fireRate);
            // If the rate was just raised, don't keep waiting on the old, longer interval.
            nextShotTime = Mathf.Min(nextShotTime, Time.time + interval);

            if (Time.time < nextShotTime) return;
            nextShotTime = Time.time + interval;
            Fire();
        }

        void Fire()
        {
            // Shots fly perfectly flat at a fixed height: the tower tracks the player left/right only,
            // never up or down, so jumping can carry the player over a shot.
            Vector3 from = muzzle != null ? muzzle.position : transform.position;
            from.y = director.shotHeight;
            Vector3 aim = director.player.transform.position - from;
            aim.y = 0f;
            if (aim.sqrMagnitude < 1e-4f) return;
            aim.Normalize();
            from += aim * 0.9f; // start at the tower's surface rather than its center

            // Scatter left/right only (yaw around world up).
            float angle = Random.Range(-director.aimScatterDegrees, director.aimScatterDegrees);
            Vector3 dir = Quaternion.AngleAxis(angle, Vector3.up) * aim;

            var go = GameObject.CreatePrimitive(PrimitiveType.Sphere);
            go.name = $"Projectile ({displayName})";
            Destroy(go.GetComponent<Collider>()); // hits are detected by sphere casts
            go.transform.position = from;
            go.transform.localScale = Vector3.one * (Projectile.Radius * 2f);
            if (director.projectileMaterial != null) go.GetComponent<Renderer>().sharedMaterial = director.projectileMaterial;
            go.AddComponent<Projectile>().Init(this, director, dir * director.projectileSpeed);
        }
    }
}

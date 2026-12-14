using System;
using UnityEngine;

namespace JevPlayground
{
    /// <summary>
    /// Flies in a straight line. Vanishes on touching anything; if that was the player,
    /// the hit is counted (and nothing else happens to the player).
    /// </summary>
    public class Projectile : MonoBehaviour
    {
        public const float Radius = 0.2f;

        public Tower Source { get; private set; }
        public Vector3 Velocity { get; private set; }

        TowerDirector director;
        float dieTime;

        public void Init(Tower source, TowerDirector director, Vector3 velocity)
        {
            Source = source;
            this.director = director;
            Velocity = velocity;
            dieTime = Time.time + director.projectileLifetime;
            director.Register(this);
        }

        void Update()
        {
            if (Time.time >= dieTime)
            {
                Destroy(gameObject);
                return;
            }

            // Sweep this frame's movement so fast projectiles can't tunnel through the player or walls.
            Vector3 step = Velocity * Time.deltaTime;
            var hits = Physics.SphereCastAll(transform.position, Radius, step.normalized, step.magnitude,
                                             Physics.DefaultRaycastLayers, QueryTriggerInteraction.Ignore);
            Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));
            foreach (var hit in hits)
            {
                if (Source != null && hit.collider.transform.IsChildOf(Source.transform)) continue;
                if (hit.collider.GetComponent<PlayerMotor>() != null) director.RegisterHit();
                Destroy(gameObject);
                return;
            }

            transform.position += step;
        }

        void OnDestroy()
        {
            if (director != null) director.Unregister(this);
        }
    }
}

using System.Collections.Generic;
using UnityEngine;

namespace JevPlayground
{
    /// <summary>
    /// Shared settings for all towers, the list of projectiles in flight, and the player's hit count.
    /// Tweak the fields in the Inspector or with the in-game panel.
    /// </summary>
    public class TowerDirector : MonoBehaviour
    {
        public PlayerMotor player;
        public Material projectileMaterial;

        public bool towersActive = true;
        [Tooltip("Shots per second, per tower.")]
        [Range(0.1f, 3f)] public float fireRate = 0.5f;
        [Tooltip("Projectile speed in m/s.")]
        [Range(2f, 40f)] public float projectileSpeed = 10f;
        [Tooltip("Max left/right angle (degrees) a shot can deviate from aiming straight at the player. No vertical scatter.")]
        [Range(0f, 20f)] public float aimScatterDegrees = 4f;
        [Tooltip("Height (m above the floor) every shot flies at. Shots are always horizontal. The player's body spans 0–2 m and a jump lifts its feet about 1.6 m. Lower shots are much easier to jump over: Jev's answers land ~0.3 s late, and at 1 m a jump only clears shots that a sidestep would also dodge.")]
        [Range(0.2f, 2.5f)] public float shotHeight = 0.5f;
        [Tooltip("Seconds before a projectile that hits nothing disappears.")]
        public float projectileLifetime = 6f;

        readonly List<Tower> towers = new();
        readonly List<Projectile> projectiles = new();

        public IReadOnlyList<Tower> Towers => towers;
        public IReadOnlyList<Projectile> Projectiles => projectiles;
        public int HitCount { get; private set; }

        public void Register(Tower t) { if (!towers.Contains(t)) towers.Add(t); }
        public void Unregister(Tower t) => towers.Remove(t);
        public void Register(Projectile p) => projectiles.Add(p);
        public void Unregister(Projectile p) => projectiles.Remove(p);

        public void RegisterHit() => HitCount++;
        public void ResetHits() => HitCount = 0;
    }
}

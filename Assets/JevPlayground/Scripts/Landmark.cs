using UnityEngine;

namespace JevPlayground
{
    /// <summary>A named thing in the arena that Jev is told about (e.g. "red pad").</summary>
    public class Landmark : MonoBehaviour
    {
        public string displayName = "landmark";
        [TextArea] public string description = "";
        [Tooltip("Horizontal distance at which the player counts as 'at' this landmark.")]
        public float reachRadius = 1.5f;

        /// <summary>Whether the player has been within reachRadius since the last reset.</summary>
        public bool Visited { get; set; }

        public bool IsPlayerAt(Vector3 playerPosition)
        {
            Vector3 d = transform.position - playerPosition;
            return new Vector2(d.x, d.z).magnitude < reachRadius;
        }
    }
}

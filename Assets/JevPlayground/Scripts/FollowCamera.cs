using UnityEngine;

namespace JevPlayground
{
    /// <summary>Fixed-angle follow camera looking north, so W on screen is always +z.</summary>
    public class FollowCamera : MonoBehaviour
    {
        public Transform target;
        public Vector3 offset = new Vector3(0f, 12f, -11f);
        public float smoothTime = 0.15f;

        Vector3 velocity;

        void LateUpdate()
        {
            if (target == null) return;
            transform.position = Vector3.SmoothDamp(transform.position, target.position + offset, ref velocity, smoothTime);
            transform.rotation = Quaternion.LookRotation(-offset, Vector3.up);
        }
    }
}

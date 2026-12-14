using UnityEngine;
using UnityEngine.InputSystem;

namespace JevPlayground
{
    /// <summary>
    /// Moves the player with a CharacterController. Input comes from the keyboard (always)
    /// and from an agent (Jev) while it holds control. Human input wins whenever it is non-zero.
    /// Movement is world-relative: W / +move.y is north (+z), D / +move.x is east (+x).
    /// </summary>
    [RequireComponent(typeof(CharacterController))]
    public class PlayerMotor : MonoBehaviour
    {
        [SerializeField] float moveSpeed = 6f;
        [SerializeField] float acceleration = 40f;
        [SerializeField] float jumpHeight = 1.6f;
        [SerializeField] float gravity = -25f;
        [SerializeField] float turnSpeed = 720f;

        CharacterController controller;
        Vector3 horizontalVelocity;
        float verticalVelocity;

        Vector2 agentMove;
        bool agentJumpQueued;

        public bool AgentHasControl { get; set; }
        public bool HumanOverriding { get; private set; }
        public bool IsGrounded => controller.isGrounded;
        public Vector3 Velocity => horizontalVelocity + Vector3.up * verticalVelocity;
        public int JumpCount { get; private set; }
        public float MoveSpeed => moveSpeed;
        public float Acceleration => acceleration;
        public float JumpHeight => jumpHeight;
        public float Gravity => gravity;

        void Awake()
        {
            controller = GetComponent<CharacterController>();
        }

        /// <summary>Held movement direction from the agent; applied until replaced.</summary>
        public void SetAgentMove(Vector2 move) => agentMove = Vector2.ClampMagnitude(move, 1f);

        /// <summary>Requests a single jump on the next frame (ignored if airborne).</summary>
        public void QueueAgentJump() => agentJumpQueued = true;

        public void ClearAgentInput()
        {
            agentMove = Vector2.zero;
            agentJumpQueued = false;
        }

        void Update()
        {
            ReadHumanInput(out Vector2 humanMove, out bool humanJump);

            HumanOverriding = AgentHasControl && humanMove.sqrMagnitude > 0.01f;
            Vector2 move = humanMove;
            bool jump = humanJump;
            if (AgentHasControl)
            {
                if (!HumanOverriding) move = agentMove;
                jump |= agentJumpQueued;
            }
            agentJumpQueued = false;

            Vector3 targetVelocity = new Vector3(move.x, 0f, move.y) * moveSpeed;
            horizontalVelocity = Vector3.MoveTowards(horizontalVelocity, targetVelocity, acceleration * Time.deltaTime);

            if (controller.isGrounded)
            {
                if (verticalVelocity < 0f) verticalVelocity = -2f;
                if (jump)
                {
                    verticalVelocity = Mathf.Sqrt(2f * jumpHeight * -gravity);
                    JumpCount++;
                }
            }
            verticalVelocity += gravity * Time.deltaTime;

            controller.Move((horizontalVelocity + Vector3.up * verticalVelocity) * Time.deltaTime);

            if (horizontalVelocity.sqrMagnitude > 0.1f)
            {
                Quaternion facing = Quaternion.LookRotation(horizontalVelocity, Vector3.up);
                transform.rotation = Quaternion.RotateTowards(transform.rotation, facing, turnSpeed * Time.deltaTime);
            }
        }

        static void ReadHumanInput(out Vector2 move, out bool jump)
        {
            move = Vector2.zero;
            jump = false;
            var kb = Keyboard.current;
            if (kb == null || PlaygroundUI.IsTyping) return;

            if (kb.wKey.isPressed || kb.upArrowKey.isPressed) move.y += 1f;
            if (kb.sKey.isPressed || kb.downArrowKey.isPressed) move.y -= 1f;
            if (kb.dKey.isPressed || kb.rightArrowKey.isPressed) move.x += 1f;
            if (kb.aKey.isPressed || kb.leftArrowKey.isPressed) move.x -= 1f;
            move = Vector2.ClampMagnitude(move, 1f);
            jump = kb.spaceKey.wasPressedThisFrame;
        }
    }
}

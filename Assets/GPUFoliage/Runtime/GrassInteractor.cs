using UnityEngine;

namespace GPUFoliage
{
    /// <summary>
    /// Attach to any GameObject (player, enemy, projectile) whose collider should push grass.
    /// Automatically registers/unregisters with GrassInteractionManager.
    /// </summary>
    public class GrassInteractor : MonoBehaviour
    {
        [Tooltip("Interaction radius. If 0, auto-detected from collider bounds.")]
        public float radius = 0f;

        [Tooltip("How strongly this interactor bends grass (0-1).")]
        [Range(0f, 1f)]
        public float strength = 1f;

        [Tooltip("Velocity smoothing (0=raw, higher=smoother). Prevents frame-spike jitter.")]
        [Range(0f, 0.95f)]
        public float velocitySmoothing = 0.25f;

        [Tooltip("Max velocity magnitude (clamps spikes from low deltaTime).")]
        public float maxVelocity = 30f;

        [Tooltip("Extra radius burst on sudden impacts (direction changes, stops).")]
        [Range(0f, 1f)]
        public float impactBurst = 0.3f;

        [Tooltip("How fast the burst decays back to normal.")]
        public float burstDecayRate = 4f;

        Vector3 _prevPos;
        Vector3 _smoothVelocity;
        Vector3 _prevVelocity;
        float _burstEnergy;

        /// <summary>World-space velocity this frame (used for directional bend in compute RT mode).</summary>
        public Vector3 Velocity { get; private set; }

        /// <summary>Effective radius after auto-detection.</summary>
        public float EffectiveRadius { get; private set; }

        void OnEnable()
        {
            _prevPos = transform.position;
            _smoothVelocity = Vector3.zero;
            _prevVelocity = Vector3.zero;
            _burstEnergy = 0f;

            if (radius <= 0f)
            {
                var col = GetComponent<Collider>();
                if (col != null)
                    EffectiveRadius = Mathf.Max(col.bounds.extents.x, col.bounds.extents.z);
                else
                    EffectiveRadius = 1f;
            }
            else
            {
                EffectiveRadius = radius;
            }

            GrassInteractionManager.Register(this);
        }

        void OnDisable()
        {
            GrassInteractionManager.Unregister(this);
        }

        void LateUpdate()
        {
            Vector3 pos = transform.position;
            float dt = Mathf.Max(Time.deltaTime, 0.001f);
            Vector3 rawVel = (pos - _prevPos) / dt;
            _prevPos = pos;

            if (rawVel.sqrMagnitude > maxVelocity * maxVelocity)
                rawVel = rawVel.normalized * maxVelocity;

            float alpha = 1f - Mathf.Pow(velocitySmoothing, dt * 60f);
            _smoothVelocity = Vector3.Lerp(_smoothVelocity, rawVel, alpha);
            Velocity = _smoothVelocity;

            float accelMag = (Velocity - _prevVelocity).magnitude;
            _burstEnergy = Mathf.Max(_burstEnergy - dt * burstDecayRate, 0f);
            if (accelMag > 5f)
                _burstEnergy = Mathf.Min(_burstEnergy + accelMag * 0.015f, impactBurst);
            _prevVelocity = Velocity;

            float baseEffective;
            if (radius <= 0f)
            {
                var col = GetComponent<Collider>();
                baseEffective = (col != null)
                    ? Mathf.Max(col.bounds.extents.x, col.bounds.extents.z)
                    : 1f;
            }
            else
            {
                baseEffective = radius;
            }

            EffectiveRadius = baseEffective + _burstEnergy;
        }
    }
}

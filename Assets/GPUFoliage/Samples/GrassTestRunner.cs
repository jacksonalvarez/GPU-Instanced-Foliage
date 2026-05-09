using UnityEngine;
using UnityEngine.InputSystem;

namespace GPUFoliage.Samples
{
    /// <summary>
    /// Drop-in third-person capsule controller for testing grass interactions.
    /// WASD / left stick to move, mouse / right stick to orbit camera.
    /// Requires: GrassInteractor (auto-added), Rigidbody, CapsuleCollider.
    /// Requires: Unity Input System package.
    /// </summary>
    [RequireComponent(typeof(CapsuleCollider))]
    [RequireComponent(typeof(Rigidbody))]
    [RequireComponent(typeof(GrassInteractor))]
    public class GrassTestRunner : MonoBehaviour
    {
        [Header("Movement")]
        public float moveSpeed = 6f;
        public float sprintMultiplier = 1.8f;
        [Range(0.01f, 0.3f)]
        public float turnSmoothing = 0.08f;

        [Header("Camera")]
        public float lookSensitivity = 2f;
        public float cameraDistance = 8f;
        public float cameraHeight = 3f;
        public float minPitch = -10f;
        public float maxPitch = 60f;

        [Header("Grass Interaction")]
        public bool dynamicRadius = true;
        public float baseRadius = 2f;
        public float sprintRadius = 3.5f;

        // Runtime state
        Vector2 _moveInput;
        Vector2 _lookInput;
        bool _sprinting;
        float _yaw;
        float _pitch = 20f;
        float _turnVel;
        Transform _camPivot;
        Camera _cam;
        GrassInteractor _interactor;
        Rigidbody _rb;

        InputAction _moveAction;
        InputAction _lookAction;
        InputAction _sprintAction;

        void Awake()
        {
            _rb = GetComponent<Rigidbody>();
            _rb.freezeRotation = true;
            _rb.interpolation = RigidbodyInterpolation.Interpolate;
            _rb.collisionDetectionMode = CollisionDetectionMode.ContinuousDynamic;

            _interactor = GetComponent<GrassInteractor>();
            _interactor.radius = baseRadius;
            _interactor.strength = 1f;

            var capsule = GetComponent<CapsuleCollider>();
            capsule.height = 2f;
            capsule.radius = 0.4f;
            capsule.center = Vector3.up;

            SetupCamera();
            SetupInput();
        }

        void SetupCamera()
        {
            _cam = Camera.main;
            if (_cam == null)
            {
                var camGO = new GameObject("GrassTestCamera");
                _cam = camGO.AddComponent<Camera>();
                _cam.tag = "MainCamera";
                _cam.nearClipPlane = 0.1f;
                _cam.farClipPlane = 1000f;
            }
            _camPivot = new GameObject("CameraOrbitPivot").transform;
            _yaw = transform.eulerAngles.y;
        }

        void SetupInput()
        {
            var playerInput = GetComponent<UnityEngine.InputSystem.PlayerInput>();
            if (playerInput != null && playerInput.actions != null)
            {
                _moveAction = playerInput.actions["Move"];
                _lookAction = playerInput.actions["Look"];
                _sprintAction = playerInput.actions["Sprint"];
            }
            else
            {
                var map = new InputActionMap("GrassTest");

                _moveAction = map.AddAction("Move", InputActionType.Value);
                _moveAction.AddCompositeBinding("2DVector")
                    .With("Up",    "<Keyboard>/w")
                    .With("Down",  "<Keyboard>/s")
                    .With("Left",  "<Keyboard>/a")
                    .With("Right", "<Keyboard>/d");
                _moveAction.AddBinding("<Gamepad>/leftStick");

                _lookAction = map.AddAction("Look", InputActionType.Value);
                _lookAction.AddBinding("<Mouse>/delta");
                _lookAction.AddBinding("<Gamepad>/rightStick").WithProcessor("scaleVector2(x=3,y=3)");

                _sprintAction = map.AddAction("Sprint", InputActionType.Button);
                _sprintAction.AddBinding("<Keyboard>/leftShift");
                _sprintAction.AddBinding("<Gamepad>/leftTrigger");

                map.Enable();
            }
        }

        void OnDestroy()
        {
            if (_camPivot != null)
                Destroy(_camPivot.gameObject);
        }

        void Update()
        {
            _moveInput = _moveAction != null ? _moveAction.ReadValue<Vector2>() : Vector2.zero;
            _lookInput = _lookAction != null ? _lookAction.ReadValue<Vector2>() : Vector2.zero;
            _sprinting = _sprintAction != null && _sprintAction.IsPressed();

            _yaw += _lookInput.x * lookSensitivity;
            _pitch -= _lookInput.y * lookSensitivity;
            _pitch = Mathf.Clamp(_pitch, minPitch, maxPitch);

            if (dynamicRadius)
            {
                float speed = _rb.linearVelocity.magnitude;
                float t = Mathf.InverseLerp(0f, moveSpeed * sprintMultiplier, speed);
                _interactor.radius = Mathf.Lerp(baseRadius, sprintRadius, t);
            }
        }

        void FixedUpdate()
        {
            if (_moveInput.sqrMagnitude < 0.01f)
            {
                Vector3 vel = _rb.linearVelocity;
                vel.x = Mathf.MoveTowards(vel.x, 0, moveSpeed * 8f * Time.fixedDeltaTime);
                vel.z = Mathf.MoveTowards(vel.z, 0, moveSpeed * 8f * Time.fixedDeltaTime);
                _rb.linearVelocity = vel;
                return;
            }

            float speed = moveSpeed * (_sprinting ? sprintMultiplier : 1f);
            Vector3 camForward = Quaternion.Euler(0, _yaw, 0) * Vector3.forward;
            Vector3 camRight = Quaternion.Euler(0, _yaw, 0) * Vector3.right;
            Vector3 moveDir = (camForward * _moveInput.y + camRight * _moveInput.x).normalized;

            Vector3 targetVel = moveDir * speed;
            targetVel.y = _rb.linearVelocity.y;
            _rb.linearVelocity = Vector3.Lerp(_rb.linearVelocity, targetVel, 12f * Time.fixedDeltaTime);

            if (moveDir.sqrMagnitude > 0.01f)
            {
                float targetAngle = Mathf.Atan2(moveDir.x, moveDir.z) * Mathf.Rad2Deg;
                float angle = Mathf.SmoothDampAngle(transform.eulerAngles.y, targetAngle, ref _turnVel, turnSmoothing);
                transform.rotation = Quaternion.Euler(0, angle, 0);
            }
        }

        void LateUpdate()
        {
            if (_camPivot == null || _cam == null) return;

            _camPivot.position = transform.position + Vector3.up * 1.2f;

            Quaternion rotation = Quaternion.Euler(_pitch, _yaw, 0);
            Vector3 offset = rotation * new Vector3(0, cameraHeight, -cameraDistance);
            Vector3 desiredPos = _camPivot.position + offset;

            if (Physics.Linecast(_camPivot.position, desiredPos, out RaycastHit hit, ~0, QueryTriggerInteraction.Ignore))
                desiredPos = hit.point + hit.normal * 0.2f;

            _cam.transform.position = Vector3.Lerp(_cam.transform.position, desiredPos, 15f * Time.deltaTime);
            _cam.transform.LookAt(_camPivot.position);
        }

#if UNITY_EDITOR
        [UnityEditor.MenuItem("GPU Foliage/Create Grass Test Runner")]
        static void CreateTestRunner()
        {
            var go = GameObject.CreatePrimitive(PrimitiveType.Capsule);
            go.name = "GrassTestRunner";
            go.transform.position = Vector3.up;

            var defaultCol = go.GetComponent<CapsuleCollider>();
            if (defaultCol != null) Object.DestroyImmediate(defaultCol);

            go.AddComponent<GrassTestRunner>();

            var renderer = go.GetComponent<MeshRenderer>();
            if (renderer != null)
            {
                var mat = new Material(Shader.Find("Universal Render Pipeline/Lit"));
                mat.color = new Color(0.2f, 0.6f, 1f);
                renderer.sharedMaterial = mat;
            }

            if (Object.FindFirstObjectByType<GrassInteractionManager>() == null)
            {
                var managerGO = new GameObject("GrassInteractionManager");
                managerGO.AddComponent<GrassInteractionManager>();
                UnityEditor.Undo.RegisterCreatedObjectUndo(managerGO, "Create Interaction Manager");
            }

            UnityEditor.Selection.activeGameObject = go;
            UnityEditor.Undo.RegisterCreatedObjectUndo(go, "Create Grass Test Runner");
            Debug.Log("[GrassTestRunner] Created test rig. WASD to move, mouse to orbit, Shift to sprint.");
        }
#endif
    }
}

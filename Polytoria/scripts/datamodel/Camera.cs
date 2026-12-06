// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Godot.Collections;
using Polytoria.Attributes;
using Polytoria.Client.Settings;
using Polytoria.Compatibility.Roblox;
using Polytoria.Scripting;
using Polytoria.Scripting.Datatypes;
using Polytoria.Shared.Misc;
using Polytoria.Utils;
using System;
using static Polytoria.Datamodel.Environment;

namespace Polytoria.Datamodel;

[Instantiable]
public sealed partial class Camera : Dynamic
{
	public const float ClipSafeMargin = 2.0f;
	public const float DefaultZoomDistance = 10.0f;
	public const float DefaultScrollSensitivity = 15.0f;
	private const float TrackpadPinchZoomSensitivity = 0.75f;
	private const float TrackpadPanSensitivity = 10.0f;

	// override default +Z forward orientation as that would be incorrect for the camera
	[ScriptProperty] new public Vector3 Forward => -GetGlobalTransform().Basis.Z.Normalized();

	private CameraModeEnum _mode;
	private float _fov = 75f;
	private bool _clipThroughWalls;
	private float _minDistance;
	private float _maxDistance = 20f;
	private float _scrollSensitivity = DefaultScrollSensitivity;
	private bool _orthographic;
	private float _lerpSpeed = 15f;
	private float _scrollLerpSpeed = 15f;
	private float _orthographicSize = 1f;
	private Vector3 _positionOffset;
	private Quaternion _rotationOffset = Quaternion.Identity;
	private bool _isFirstPerson;
	private float _sensitivityMultipler = 1f;
	private bool _canLock = true;
	private float _xSpeed = 120.0f;
	private float _ySpeed = 120.0f;
	private bool _followLerp = false;
	private bool _dragPanning = false;
	private bool _ctrlLocked = false;
	private bool _alwaysLocked = false;

	private float _near = 0.05f;
	private float _far = 4000f;

	private float _moveSpeed = 8f;
	private readonly float _rotateSpeed = 0.005f;
	private Dynamic? _target = null;
	private Instance? _robloxCameraSubject;
	private RobloxCFrame _robloxFocus = RobloxCFrame.New(0, 0, -1);
	private RobloxEnumItem? _robloxCameraType;

	private bool _isMouseCaptured;
	private Vector2I _lastMousePosition;

	private Vector2 _currentRotation = Vector2.Zero;
	private Vector3 _currentMovement = Vector3.Zero;

	private Vector3 _targetRotation = new(0, 180, 0);
	private float _targetZoom = DefaultZoomDistance;
	private float _currentZoom = DefaultZoomDistance;
	private float _distance = DefaultZoomDistance;
	private bool _turning = false;
	private Vector2 _turnStartPos;
	private Node3D _turnX = null!;
	private Node3D _turnY = null!;
	private Node3D _turnY2 = null!;
	private InputHelper _inputHelper = null!;
	private Polytoria.Datamodel.Services.InputService? _focusInputOwner;
	private PTSignalConnection _focusInputFocusedConnection;
	private PTSignalConnection _focusInputUnfocusedConnection;
	private long _focusInputGeneration;
	private bool _focusInputRetiring;

	internal Camera3D Camera3D = null!;
	internal bool IsTurning => _turning;

	[Editable, ScriptProperty, DefaultValue(CameraModeEnum.Follow)]
	public CameraModeEnum Mode
	{
		get => _mode;
		set
		{
			if (!Enum.IsDefined(value)) return;
			_mode = value;
			_robloxCameraType = null;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(75)]
	public float FOV
	{
		get => _fov;
		set
		{
			if (!float.IsFinite(value)) return;
			_fov = Mathf.Clamp(value, 1f, 179f);
			if (Camera3D != null) Camera3D.Fov = _fov;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(false)]
	public bool ClipThroughWalls
	{
		get => _clipThroughWalls;
		set
		{
			_clipThroughWalls = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(0f)]
	public float MinDistance
	{
		get => _minDistance;
		set
		{
			if (!float.IsFinite(value)) return;
			_minDistance = Mathf.Max(0f, value);
			if (_maxDistance < _minDistance) _maxDistance = _minDistance;
			LimitZoomDistance();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(20f)]
	public float MaxDistance
	{
		get => _maxDistance;
		set
		{
			if (!float.IsFinite(value)) return;
			_maxDistance = Mathf.Max(_minDistance, value);
			LimitZoomDistance();
			OnPropertyChanged();
		}
	}

	[ScriptProperty]
	public float Distance
	{
		get => _distance;
		set
		{
			if (!float.IsFinite(value)) return;
			_targetZoom = value;
			LimitZoomDistance();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(DefaultScrollSensitivity)]
	public float ScrollSensitivity
	{
		get => _scrollSensitivity;
		set
		{
			if (!float.IsFinite(value)) return;
			_scrollSensitivity = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(false)]
	public bool Orthographic
	{
		get => _orthographic;
		set
		{
			_orthographic = value;
			if (Camera3D != null)
				Camera3D.Projection = value ? Camera3D.ProjectionType.Orthogonal : Camera3D.ProjectionType.Perspective;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(false)]
	public bool FollowLerp
	{
		get => _followLerp;
		set { _followLerp = value; OnPropertyChanged(); }
	}

	[Editable, ScriptProperty, DefaultValue(15f)]
	public float LerpSpeed
	{
		get => _lerpSpeed;
		set
		{
			if (!float.IsFinite(value)) return;
			_lerpSpeed = Mathf.Max(0f, value);
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(1f)]
	public float OrthographicSize
	{
		get => _orthographicSize;
		set
		{
			if (!float.IsFinite(value)) return;
			_orthographicSize = Mathf.Max(0.001f, value);
			if (Camera3D != null) Camera3D.Size = _orthographicSize;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(0.05f)]
	public float Near
	{
		get => _near;
		set
		{
			if (!float.IsFinite(value)) return;
			_near = Mathf.Max(0.001f, value);
			if (_far <= _near) _far = _near + 0.001f;
			if (Camera3D != null)
			{
				if (Camera3D.Far <= _near) Camera3D.Far = _far;
				Camera3D.Near = _near;
			}
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, DefaultValue(4000f)]
	public float Far
	{
		get => _far;
		set
		{
			if (!float.IsFinite(value)) return;
			_far = Mathf.Max(_near + 0.001f, value);
			if (Camera3D != null) Camera3D.Far = _far;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Vector3 PositionOffset
	{
		get => _positionOffset;
		set
		{
			if (!value.IsFinite()) return;
			_positionOffset = value;
			OnPropertyChanged();
		}
	}

	[ScriptProperty, CloneIgnore, SaveIgnore]
	public Quaternion QuaternionOffset
	{
		get => _rotationOffset;
		set
		{
			if (!float.IsFinite(value.X) || !float.IsFinite(value.Y) || !float.IsFinite(value.Z) || !float.IsFinite(value.W)
				|| value.LengthSquared() < 0.000001f) return;
			_rotationOffset = value.Normalized();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Vector3 RotationOffset
	{
		get => MathUtils.Vector3RadToDeg(_rotationOffset.GetEuler());
		set
		{
			if (!value.IsFinite()) return;
			_rotationOffset = Quaternion.FromEuler(MathUtils.Vector3DegToRad(value));
			OnPropertyChanged();
		}
	}

	[ScriptProperty]
	public bool IsFirstPerson
	{
		get => _isFirstPerson;
		private set
		{
			_isFirstPerson = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool CanLock
	{
		get => _canLock;
		set
		{
			_canLock = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float SensitivityMultiplier
	{
		get => _sensitivityMultipler;
		set
		{
			if (!float.IsFinite(value)) return;
			_sensitivityMultipler = value;
			OnPropertyChanged();
		}
	}

	[ScriptProperty]
	public float Sensitivity
	{
		get => ClientSettingsService.Instance.Get<float>(ClientSettingKeys.General.CameraSensitivity) * _sensitivityMultipler;
	}

	[ScriptProperty]
	public float HorizontalSpeed
	{
		get => _xSpeed;
		set { if (float.IsFinite(value)) _xSpeed = value; }
	}

	[ScriptProperty]
	public float VerticalSpeed
	{
		get => _ySpeed;
		set { if (float.IsFinite(value)) _ySpeed = value; }
	}

	[Editable, ScriptProperty, DefaultValue(15f)]
	public float ScrollLerpSpeed
	{
		get => _scrollLerpSpeed;
		set
		{
			if (!float.IsFinite(value)) return;
			_scrollLerpSpeed = Mathf.Max(0f, value);
			OnPropertyChanged();
		}
	}

	[ScriptProperty]
	public bool CtrlLocked
	{
		get => _ctrlLocked;
		set
		{
			_ctrlLocked = value;
			if (_ctrlLocked)
			{
				if (!_dragPanning)
				{
					StartTurning();
				}
			}
			else
			{
				if (!AlwaysLocked && !_dragPanning)
				{
					StopTurning();
				}
			}
			OnPropertyChanged();
		}
	}

	[ScriptProperty]
	public bool AlwaysLocked
	{
		get => _alwaysLocked;
		set
		{
			_alwaysLocked = value;
			if (_alwaysLocked)
			{
				CtrlLocked = true;
			}
			OnPropertyChanged();
		}
	}

	[ScriptProperty]
	public Dynamic? Target
	{
		get
		{
			if (_target != null && _target.IsDeleted)
			{
				_target = null;
			}
			return _target;
		}
		set => _target = value;
	}

	[ScriptLegacyProperty("CameraSubject")]
	public Instance? RobloxCameraSubject
	{
		get
		{
			if (_robloxCameraSubject is { IsDeleted: true })
			{
				_robloxCameraSubject = null;
				Target = null;
			}
			return _robloxCameraSubject ?? Target;
		}
		set
		{
			_robloxCameraSubject = value;
			Target = ResolveRobloxCameraTarget(value);
			OnPropertyChanged();
		}
	}

	[ScriptLegacyProperty("CameraType")]
	public RobloxEnumItem RobloxCameraType
	{
		get => _robloxCameraType ?? RobloxEnumLibrary.CreateItem("CameraType",
			Mode switch { CameraModeEnum.Scripted => "Scriptable", CameraModeEnum.Free => "Fixed", _ => "Custom" });
		set
		{
			if (value == null || value.EnumType != "CameraType")
				throw new ArgumentException("Expected Enum.CameraType.", nameof(value));
			_robloxCameraType = RobloxEnumLibrary.CreateItem("CameraType", value.Name);
			_mode = _robloxCameraType.Name switch
			{
				"Scriptable" or "Fixed" or "Attach" or "Watch" => CameraModeEnum.Scripted,
				_ => CameraModeEnum.Follow,
			};
			OnPropertyChanged(nameof(Mode));
			OnPropertyChanged();
		}
	}
	[Editable]
	public int RobloxCameraTypeValue
	{
		get => (int)Mode;
		set => Mode = value switch { 1 => CameraModeEnum.Free, 2 => CameraModeEnum.Scripted, _ => CameraModeEnum.Follow };
	}

	[ScriptLegacyProperty("FieldOfView")]
	public float RobloxFieldOfView { get => FOV; set => FOV = Mathf.Clamp(value, 1f, 120f); }

	[ScriptLegacyProperty("Focus")]
	public RobloxCFrame RobloxFocus
	{
		get => _robloxFocus;
		set { _robloxFocus = value ?? RobloxCFrame.New(0, 0, -1); OnPropertyChanged(); }
	}
	[Editable]
	public Transform3D RobloxFocusTransform { get => _robloxFocus.ToGodot(); set => RobloxFocus = RobloxCFrame.FromGodot(value); }

	private static Dynamic? ResolveRobloxCameraTarget(Instance? value)
	{
		if (value is Dynamic dynamic) return dynamic;
		for (Instance? current = value?.Parent; current != null; current = current.Parent)
			if (current is Dynamic parentDynamic) return parentDynamic;
		return null;
	}

	[ScriptEnum]
	public enum CameraModeEnum
	{
		Follow = 0,
		Free = 1,
		Scripted = 2,
	}

	public enum LegacyCameraModeEnum
	{
		FollowPlayer = 0,
		Free = 1,
		Scripted = 2,
	}

	[ScriptProperty]
	public PTSignal FirstPersonEntered { get; private set; } = new();

	[ScriptProperty]
	public PTSignal FirstPersonExited { get; private set; } = new();

	/// <summary>
	/// Should camera be updating itself or not.
	/// </summary>
	internal bool UpdateCameraSelf = true;

	public override void EnterTree()
	{
		// keep the current camera current
		EnforceCurrentCam();

		base.EnterTree();
	}

	public override void ExitTree()
	{
		// keep the current camera current
		EnforceCurrentCam();

		base.ExitTree();
	}

	private void EnforceCurrentCam()
	{
		// idk godot
		Callable.From(() =>
		{
			Root.Environment?.EnforceCamera();
		}).CallDeferred();
	}


	public override void Init()
	{
		base.Init();

		GDNode.AddChild(_inputHelper = new(), @internal: Node.InternalMode.Back);
		_inputHelper.GodotUnhandledInputEvent += OnInput;
		_inputHelper.GodotInputEvent += OnInputEarly;

		GDNode3D.AddChild(Camera3D = new());
		Camera3D.Fov = _fov;
		Camera3D.Projection = _orthographic ? Camera3D.ProjectionType.Orthogonal : Camera3D.ProjectionType.Perspective;
		Camera3D.Size = _orthographicSize;
		Camera3D.Near = _near;
		Camera3D.Far = _far;

		_turnX = new Node3D();
		_turnY = new Node3D();
		_turnY2 = new Node3D();
		_turnX.AddChild(_turnY);
		_turnX.AddChild(_turnY2);
		GDNode3D.GetParent().AddChild(_turnX);

		FOV = 75;

		BindFocusInputService(Root.Input);

		if (!_focusInputRetiring) SetProcess(true);
	}

	public override void PreDelete()
	{
		if (_focusInputRetiring) return;
		_focusInputRetiring = true;
		try { BindFocusInputService(null); }
		finally
		{
			if (GodotObject.IsInstanceValid(_inputHelper))
			{
				_inputHelper.GodotUnhandledInputEvent -= OnInput;
				_inputHelper.GodotInputEvent -= OnInputEarly;
				if (!_inputHelper.IsQueuedForDeletion()) _inputHelper.QueueFree();
			}
			if (GodotObject.IsInstanceValid(_turnX) && !_turnX.IsQueuedForDeletion()) _turnX.QueueFree();
			base.PreDelete();
		}
	}

	private void BindFocusInputService(Polytoria.Datamodel.Services.InputService? input)
	{
		if (_focusInputRetiring) input = null;
		if (ReferenceEquals(_focusInputOwner, input)) return;
		long generation = ++_focusInputGeneration;
		var focused = _focusInputFocusedConnection;
		var unfocused = _focusInputUnfocusedConnection;
		_focusInputOwner = null;
		_focusInputFocusedConnection = default;
		_focusInputUnfocusedConnection = default;
		try { focused.Disconnect(); }
		finally { unfocused.Disconnect(); }
		if (input == null || _focusInputRetiring || generation != _focusInputGeneration) return;
		_focusInputOwner = input;
		try
		{
			// Subscribed can retire or rebind this camera before Connect returns.
			// Tokens ensure cleanup cannot disconnect a newer equal delegate.
			focused = input.GameFocused.Connect(new PTCallback(_ =>
			{
				if (!_focusInputRetiring && generation == _focusInputGeneration) OnGameFocused();
			}));
			if (_focusInputRetiring || generation != _focusInputGeneration)
			{
				focused.Disconnect();
				return;
			}
			_focusInputFocusedConnection = focused;
			unfocused = input.GameUnfocused.Connect(new PTCallback(_ =>
			{
				if (!_focusInputRetiring && generation == _focusInputGeneration) OnGameUnfocused();
			}));
			if (_focusInputRetiring || generation != _focusInputGeneration) unfocused.Disconnect();
			else _focusInputUnfocusedConnection = unfocused;
		}
		catch
		{
			if (generation == _focusInputGeneration) BindFocusInputService(null);
			throw;
		}
	}

	public override void Process(double delta)
	{
		if (UpdateCameraSelf)
		{
			CameraProcess(delta);
		}
		base.Process(delta);
	}

	internal void CameraProcess(double delta)
	{
		if (Root.Environment.CurrentCamera != this) return;
		if (Mode == CameraModeEnum.Follow && Target != null)
		{
			if (Root.Input.IsGameFocused)
			{
				if (Input.IsActionPressed("zoom_in"))
				{
					_targetZoom -= ScrollSensitivity / 0.4f * (float)delta;
				}
				if (Input.IsActionPressed("zoom_out"))
				{
					_targetZoom += ScrollSensitivity / 0.4f * (float)delta;
				}

				// Handle Controller Right stick input
				float xAxis = Input.GetAxis("cam_rightward", "cam_leftward");
				float yAxis = Input.GetAxis("cam_downward", "cam_upward");

				_targetRotation += new Vector3(yAxis * VerticalSpeed * 2, xAxis * HorizontalSpeed * 3, 0) * (Sensitivity * (float)delta);
				LimitRotation();
			}

			Vector3 computedPosition = Target.Position + PositionOffset;
			Quaternion computedRotation = QuaternionOffset * Quaternion.FromEuler(MathUtils.Vector3DegToRad(_targetRotation));

			_turnX.GlobalPosition = computedPosition;
			_turnX.Quaternion = computedRotation;

			LimitZoomDistance();

			if ((IsFirstPerson || AlwaysLocked) && Root.Input.IsGameFocused)
			{
				if (Root.Input.CursorLocked)
				{
					Root.Input.CursorVisible = false;
					Input.MouseMode = Input.MouseModeEnum.Captured;
					Root.Input.OverrideMousePosTo = GDNode.GetViewport().GetVisibleRect().GetCenter();
					Root.Input.OverrideMousePos = true;
					_turning = true;
				}
				else
				{
					_turning = false;
					Root.Input.OverrideMousePos = false;
				}
			}

			if (_targetZoom <= 0)
			{
				if (!IsFirstPerson)
				{
					EnterFirstPerson();
				}
			}
			else
			{
				if (IsFirstPerson)
				{
					ExitFirstPerson();
				}
			}

			_currentZoom = Mathf.Lerp(_currentZoom, _targetZoom, MathUtils.ExpDecay((float)delta, ScrollLerpSpeed));
			float finalizedZoom = _currentZoom;

			_turnY2.Position = new Vector3(0, 0, _currentZoom);

			if (!ClipThroughWalls)
			{
				Vector3 desiredCamPos = _turnY2.GlobalPosition;
				Vector3 origin = computedPosition;

				PhysicsDirectSpaceState3D spaceState = Camera3D.GetWorld3D().DirectSpaceState;
				using PhysicsRayQueryParameters3D query = PhysicsRayQueryParameters3D.Create(origin, desiredCamPos);
				query.HitFromInside = false;

				bool fullLayers = Root.IsRobloxCompatibilityWorld;
				query.CollisionMask = fullLayers ? uint.MaxValue : Entity.CameraClipCollisionLayerMask;
				var excluded = new Godot.Collections.Array<Rid>();
				using var excludedOwner = (Godot.Collections.Array)excluded;
				for (int attempt = 0; attempt < 64; attempt++)
				{
					using var result = spaceState.IntersectRay(query);
					if (result.Count == 0) break;
					if (fullLayers && result["collider"].AsGodotObject() is Node node
						&& GetNetObjFromProxy(node) is Entity entity && entity.Color.A <= 0.5f)
					{
						excluded.Add(result["rid"].AsRid());
						query.Exclude = excluded;
						continue;
					}
					Vector3 hitPoint = (Vector3)result["position"];
					float hitDist = origin.DistanceTo(hitPoint) - ClipSafeMargin;
					finalizedZoom = Mathf.Max(0, hitDist);
					break;
				}
			}

			_distance = finalizedZoom;

			_turnY.Position = new Vector3(0, 0, _distance);

			Vector3 posSetto = _turnY.GlobalPosition;

			// Apply position/rotation
			if (FollowLerp)
			{
				GDNode3D.GlobalPosition = GDNode3D.GlobalPosition.Lerp(posSetto, MathUtils.ExpDecay((float)delta, LerpSpeed));
			}
			else
			{
				GDNode3D.GlobalPosition = posSetto;
			}

			GDNode3D.GlobalBasis = _turnY.GlobalBasis;
		}
		else if (Mode == CameraModeEnum.Free)
		{
			if (Input.IsKeyPressed(Key.Ctrl)) return;
			if (!Root.Input.IsGameFocused) return;
			Vector2 horizontalInput = Input.GetVector("leftward", "rightward", "forward", "backward");
			float verticalInput = Input.GetAxis("downward", "upward");

			float speedMultipler = 1;

			if (Input.IsActionPressed("freelook_shift"))
			{
				speedMultipler = 1.75f;
			}

			_currentMovement.X = horizontalInput.X;
			_currentMovement.Y = verticalInput;
			_currentMovement.Z = horizontalInput.Y;

			if (_currentMovement == Vector3.Zero && _currentRotation == Vector2.Zero)
			{
				return;
			}

			Transform3D temp = GetGlobalTransform();

			if (_currentRotation.X != 0)
			{
				temp.Basis = new Basis(Vector3.Up, _currentRotation.X * _rotateSpeed) * temp.Basis;
				_currentRotation.X = 0;
			}

			if (_currentRotation.Y != 0)
			{
				temp.Basis *= new Basis(Vector3.Right, _currentRotation.Y * _rotateSpeed);
				_currentRotation.Y = 0;
			}

			if (_currentMovement != Vector3.Zero)
			{
				temp.Origin += temp.Basis * (_currentMovement * (_moveSpeed * speedMultipler) * (float)delta);
			}

			SetGlobalTransform(temp);
		}
	}

	private void LimitZoomDistance()
	{
		// Limit zoom distance
		if (_targetZoom < MinDistance)
		{
			_targetZoom = MinDistance;
		}
		if (_targetZoom > MaxDistance)
		{
			_targetZoom = MaxDistance;
		}
	}
	private void EnterFirstPerson()
	{
		if (Mode != CameraModeEnum.Follow) return;
		IsFirstPerson = true;
		_targetZoom = 0;
		if (!CtrlLocked && !_dragPanning)
		{
			Root.Input.CursorVisible = false;
			Root.Input.CursorLocked = true;
			StartTurning();
		}
		FirstPersonEntered?.Invoke();
	}

	private void ExitFirstPerson(bool resetZoom = false)
	{
		if (Mode != CameraModeEnum.Follow) return;
		IsFirstPerson = false;
		if (resetZoom)
		{
			_targetZoom = DefaultZoomDistance;
		}
		if (!CtrlLocked && !_dragPanning)
		{
			Root.Input.CursorVisible = true;
			Root.Input.CursorLocked = false;
			StopTurning();
		}
		FirstPersonExited?.Invoke();
	}

	private void OnGameFocused()
	{
		if (AlwaysLocked)
		{
			CtrlLocked = true;
		}

		if (IsFirstPerson || AlwaysLocked || CtrlLocked || _dragPanning)
		{
			StartTurning();
		}
	}

	private void OnGameUnfocused()
	{
		_dragPanning = false;
		if (_turning)
		{
			StopTurning();
		}
	}

	private void ToggleFirstPerson()
	{
		if (IsFirstPerson)
		{
			ExitFirstPerson(true);
		}
		else
		{
			EnterFirstPerson();
		}
	}

	private void StartTurning()
	{
		if (Mode != CameraModeEnum.Follow) return;
		_turning = true;

		_turnStartPos = GDNode.GetViewport().GetMousePosition();

		if (!Root.Input.CursorLocked)
		{
			Root.Input.CursorLocked = true;
			Root.Input.OverrideMousePos = false;
			return;
		}

		Vector2 screenCenter = GDNode.GetViewport().GetVisibleRect().GetCenter();
		GDNode.GetViewport().WarpMouse(screenCenter);

		Root.Input.OverrideMousePosTo = Root.Input.MousePosition;
		Root.Input.OverrideMousePos = true;
		Input.MouseMode = Input.MouseModeEnum.Captured;
	}

	private void StopTurning()
	{
		if (Mode != CameraModeEnum.Follow) return;
		_turning = false;
		if (!Root.Input.CursorLocked)
		{
			Root.Input.CursorVisible = true;
			Root.Input.OverrideMousePos = false;
		}
		else
		{
			Root.Input.CursorVisible = true;
			Root.Input.CursorLocked = false;
			Root.Input.OverrideMousePos = false;
		}
		GDNode.GetViewport().WarpMouse(_turnStartPos);
#if GODOT_WINDOWS
		GDNode.GetViewport().WarpMouse(_turnStartPos); // Workaround for godotengine/godot#119205
#endif
	}

	private void OnInput(InputEvent @event)
	{
		if (Root.Environment.CurrentCamera != this) return;

		if (!Root.Input.IsGameFocused) return;
		if (@event is InputEventMouseButton btnEvent2)
		{
			if (btnEvent2.Pressed)
			{
				// Handle scroll events
				switch (btnEvent2.ButtonIndex)
				{
					case MouseButton.WheelUp:
						_targetZoom -= ScrollSensitivity / 5;
						break;

					case MouseButton.WheelDown:
						_targetZoom += ScrollSensitivity / 5;
						break;
				}
			}
		}
		else if (@event is InputEventMagnifyGesture magnifyGesture)
		{
			ZoomByMagnifyGesture(magnifyGesture);
		}
		else if (@event is InputEventPanGesture panGesture)
		{
			RotateByPanGesture(panGesture);
		}

		if (Mode == CameraModeEnum.Scripted) return;

		if (Mode == CameraModeEnum.Free)
		{
			HandleFreeCam(@event);
			return;
		}

		if (@event is InputEventMouseButton btnEvent)
		{
			if (btnEvent.ButtonIndex == MouseButton.Right)
			{
				if (IsFirstPerson || CtrlLocked || AlwaysLocked)
				{
					if (!btnEvent.Pressed)
					{
						_dragPanning = false;
					}
					if (AlwaysLocked) return;
				}
				else if (btnEvent.Pressed)
				{
					if (!Root.Input.CursorLocked)
					{
						_dragPanning = true;
						StartTurning();
						Root.Input.CursorLocked = true;
						Root.Input.CursorVisible = false;
					}
				}
				else
				{
					_dragPanning = false;
					if (_turning)
					{
						StopTurning();
						Root.Input.CursorLocked = false;
						Root.Input.CursorVisible = true;
					}
				}
			}
		}

		// Toggle first person
		if (@event.IsActionPressed("cam_toggle_firstperson"))
		{
			ToggleFirstPerson();
		}

		// Ctrl Lock Toggle
		if (CanLock && @event.IsActionPressed("ctrllock") && !IsFirstPerson && ClientSettingsService.Instance.Get<bool>(ClientSettingKeys.General.CtrlLock))
		{
			if (AlwaysLocked) return;
			CtrlLocked = !CtrlLocked;
		}
	}

	private void OnInputEarly(InputEvent @event)
	{
		if (Root.Environment.CurrentCamera != this) return;
		if (!Root.Input.IsGameFocused) return;

		if (@event is InputEventMouseMotion mouseEvent)
		{
			if (Root.Input.IsTouchscreen) return;
			if (_turning && Root.Input.CursorLocked)
			{
				RotateCamera(mouseEvent.Relative);
			}
		}
	}

	private void HandleFreeCam(InputEvent @event)
	{
		if (@event is InputEventMouseButton button)
		{
			if (button.ButtonIndex == MouseButton.Right)
			{
				if (button.Pressed)
				{
					_lastMousePosition = (Vector2I)GDNode.GetViewport().GetMousePosition();
					Input.MouseMode = Input.MouseModeEnum.Captured;
					_isMouseCaptured = true;
				}
				else
				{
					_isMouseCaptured = false;
					Input.MouseMode = Input.MouseModeEnum.Visible;
					Vector2 globalMousePos = GDNode.GetViewport().GetScreenTransform().Origin + _lastMousePosition;
					Input.WarpMouse(globalMousePos);
#if GODOT_WINDOWS
					Input.WarpMouse(globalMousePos); // Workaround for godotengine/godot#119205
#endif

					_currentMovement = Vector3.Zero;
					_currentRotation = Vector2.Zero;
				}
			}
			else if (button.Pressed)
			{
				// Handle scroll zoom/speed
				if (button.ButtonIndex == MouseButton.WheelUp)
				{
					if (_isMouseCaptured)
					{
						_moveSpeed = Mathf.Clamp(MathF.Round(_moveSpeed * 2, 1), 2, 1024);
					}
					else
					{
						SnapForward();
					}
				}
				else if (button.ButtonIndex == MouseButton.WheelDown)
				{
					if (_isMouseCaptured)
					{
						_moveSpeed = Mathf.Clamp(MathF.Round(_moveSpeed / 2), 2, 1024);
					}
					else
					{
						SnapBackward();
					}
				}
			}
		}
		else if (_isMouseCaptured)
		{
			if (@event is InputEventMouseMotion motion)
			{
				_currentRotation = -new Vector2(motion.ScreenRelative.X, motion.ScreenRelative.Y);
			}
		}

		if (@event.IsActionPressed("camera_snap_forward"))
		{
			SnapForward();
		}
		else if (@event.IsActionPressed("camera_snap_backward"))
		{
			SnapBackward();
		}

#if CREATOR
		if (@event.IsActionPressed("freelook_goto_target"))
		{
			MoveToSelected();
		}
#endif
	}

	private void SnapForward()
	{
		Position += Forward * _moveSpeed / 10;
	}

	private void SnapBackward()
	{
		Position += Forward * -_moveSpeed / 10;
	}

	private void ZoomByMagnifyGesture(InputEventMagnifyGesture magnifyGesture)
	{
		float zoomDelta = Mathf.Clamp(magnifyGesture.Factor - 1f, -1f, 1f);

		if (Mathf.IsZeroApprox(zoomDelta))
		{
			return;
		}

		_targetZoom -= ScrollSensitivity * TrackpadPinchZoomSensitivity * zoomDelta;
		LimitZoomDistance();
	}

	private void RotateByPanGesture(InputEventPanGesture panGesture)
	{
		if (Mode != CameraModeEnum.Follow) return;
		if (Root.Input.IsTouchscreen) return;

		RotateCamera(-panGesture.Delta * TrackpadPanSensitivity);
	}

	private void RotateCamera(Vector2 delta)
	{
		_targetRotation += new Vector3(
			delta.Y / -5 * VerticalSpeed * 0.02f,
			delta.X / -5 * HorizontalSpeed * 0.02f,
			0
		) * Sensitivity;

		LimitRotation();
	}

	public void ReceiveDragTouchInput(InputEventScreenDrag dragEvent)
	{
		_targetRotation += new Vector3(dragEvent.Relative.Y / -5, dragEvent.Relative.X / -5, 0) * Sensitivity * 2;
		LimitRotation();
	}

	private void LimitRotation()
	{
		if (!_targetRotation.IsFinite())
		{
			_targetRotation = new Vector3(0, 180, 0);
		}
		_targetRotation.X = Mathf.Clamp(_targetRotation.X, -89, 89);
		_targetRotation.Y = Mathf.Wrap(_targetRotation.Y, -180, 180);
	}

	[ScriptMethod]
	public bool IsPositionInView(Vector3 pos)
	{
		return Camera3D.IsPositionInFrustum(pos);
	}

	[ScriptMethod]
	public bool IsPositionBehind(Vector3 pos)
	{
		return Camera3D.IsPositionBehind(pos);
	}

	[ScriptMethod]
	public RayResult? ViewportPointToRay(Vector2 pos, Instance[]? ignoreList = null, float maxDistance = 10000f, uint passthroughMask = 0)
	{
		Viewport viewport = GDNode.GetViewport();
		Vector2 size = viewport.GetVisibleRect().Size;
		Vector2 screenPos = new(pos.X * size.X, pos.Y * size.Y);
		Vector3 rayOrigin = Camera3D.ProjectRayOrigin(screenPos);
		Vector3 rayDir = Camera3D.ProjectRayNormal(screenPos);
		return Root.Environment.Raycast(rayOrigin, rayDir, maxDistance, ignoreList, passthroughMask);
	}

	[ScriptMethod]
	public RayResult? ScreenPointToRay(Vector2 pos, Instance[]? ignoreList = null, float maxDistance = 10000f, uint passthroughMask = 0)
	{
		Vector3 rayOrigin = Camera3D.ProjectRayOrigin(pos);
		Vector3 rayDir = Camera3D.ProjectRayNormal(pos);
		return Root.Environment.Raycast(rayOrigin, rayDir, maxDistance, ignoreList, passthroughMask);
	}

	[ScriptMethod]
	public Vector2 ViewportToScreenPoint(Vector2 pos)
	{
		Viewport viewport = GDNode.GetViewport();
		Vector2 size = viewport.GetVisibleRect().Size;
		return new Vector2(pos.X * size.X, pos.Y * size.Y);
	}

	[ScriptMethod]
	public Vector3 ViewportToWorldPoint(Vector2 pos)
	{
		Viewport viewport = GDNode.GetViewport();
		Vector2 size = viewport.GetVisibleRect().Size;
		Vector2 screenPos = new(pos.X * size.X, pos.Y * size.Y);
		Vector3 origin = Camera3D.ProjectRayOrigin(screenPos);
		Vector3 direction = Camera3D.ProjectRayNormal(screenPos);
		return origin + direction * Camera3D.Near;
	}

	[ScriptMethod]
	public Vector2 WorldToViewportPoint(Vector3 pos)
	{
		Viewport viewport = GDNode.GetViewport();
		Vector2 screenPos = Camera3D.UnprojectPosition(pos);
		Vector2 size = viewport.GetVisibleRect().Size;
		return new Vector2(screenPos.X / size.X, screenPos.Y / size.Y);
	}

	[ScriptMethod]
	public Vector2 WorldToScreenPoint(Vector3 pos)
	{
		Vector2 unprojected = Camera3D.UnprojectPosition(pos);
		return unprojected;
	}

	[ScriptLegacyProperty("ViewportSize")]
	public PTVector2 RobloxViewportSize => PTVector2.FromGDClass(GetRobloxViewportSize());

	[ScriptLegacyProperty("NearPlaneZ")]
	public float RobloxNearPlaneZ => -(GodotObject.IsInstanceValid(Camera3D) ? Camera3D.Near : Near);

	[ScriptLegacyMethod("GetRenderCFrame")]
	public RobloxCFrame RobloxGetRenderCFrame() =>
		GodotObject.IsInstanceValid(Camera3D) && Camera3D.IsInsideTree()
			? RobloxCFrame.FromGodot(Camera3D.GetCameraTransform())
			: RobloxCFrame;

	private Vector2 GetRobloxViewportSize() =>
		GodotObject.IsInstanceValid(Camera3D) && Camera3D.IsInsideTree()
			? Camera3D.GetViewport().GetVisibleRect().Size : Vector2.Zero;

	[ScriptLegacyMethod("ViewportPointToRay")]
	public RobloxRay RobloxPointToRay(float x, float y, float depth = 0)
	{
		if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(depth))
			throw new ArgumentException("Camera coordinates and depth must be finite.");
		if (GetRobloxViewportSize() == Vector2.Zero)
			throw new InvalidOperationException("Camera has no active viewport.");
		Vector2 point = new(x, y);
		Vector3 direction = Camera3D.ProjectRayNormal(point);
		Vector3 origin = Camera3D.ProjectRayOrigin(point) + direction * depth;
		return RobloxRay.New(PTVector3.FromGDClass(RobloxCFrame.ToRoblox(origin)),
			PTVector3.FromGDClass(RobloxCFrame.ToRoblox(direction)));
	}

	[ScriptLegacyMethod("ScreenPointToRay")]
	public RobloxRay RobloxScreenPointToRay(float x, float y, float depth = 0) => RobloxPointToRay(x, y, depth);

	[ScriptLegacyMethod("WorldToViewportPoint", ConvertParamsToGD = false)]
	public object?[] RobloxWorldToPoint(PTVector3 position)
	{
		Vector3 world = RobloxCFrame.ToGodot(position.vector);
		if (!world.IsFinite()) throw new ArgumentException("Camera position must be finite.", nameof(position));
		Vector2 size = GetRobloxViewportSize();
		if (size == Vector2.Zero) return [PTVector3.Zero, false];
		Vector2 point = Camera3D.UnprojectPosition(world);
		float depth = -(Camera3D.GlobalTransform.AffineInverse() * world).Z;
		bool visible = depth > 0 && point.X >= 0 && point.Y >= 0 && point.X < size.X && point.Y < size.Y;
		return [PTVector3.New(point.X, point.Y, depth), visible];
	}

	[ScriptLegacyMethod("WorldToScreenPoint", ConvertParamsToGD = false)]
	public object?[] RobloxWorldToScreenPoint(PTVector3 position) => RobloxWorldToPoint(position);

	[ScriptMethod]
	public Vector2 ScreenToViewportPoint(Vector2 pos)
	{
		Vector2 size = GetRobloxViewportSize();
		if (size.X <= 0 || size.Y <= 0) return Vector2.Zero;
		return new Vector2(pos.X / size.X, pos.Y / size.Y);
	}

	[ScriptMethod]
	public Vector3 ScreenToWorldPoint(Vector2 pos)
	{
		Vector3 rayOrigin = Camera3D.ProjectRayOrigin(new(pos.X, pos.Y));
		Vector3 rayDir = Camera3D.ProjectRayNormal(new(pos.X, pos.Y));
		return rayOrigin + rayDir * Camera3D.Near;
	}


#if CREATOR
	public async void MoveToSelected()
	{
		Instance[] targets = [.. Root.CreatorContext.Selections.SelectedInstances];

		if (targets.Length == 0)
			return;

		// Calculate bounding box of all selected instances
		Aabb combinedBounds = new();
		bool first = true;

		foreach (Instance t in targets)
		{
			if (t is Dynamic dyn)
			{
				Aabb bounds = dyn.CalculateBounds();
				if (first)
				{
					combinedBounds = bounds;
					first = false;
				}
				else
				{
					combinedBounds = combinedBounds.Merge(bounds);
				}
			}
		}

		if (first) // No valid bounds found
			return;

		Vector3 center = combinedBounds.GetCenter();
		Vector3 size = combinedBounds.Size;

		float radius = size.Length() * 0.5f;

		float fovRadians = Mathf.DegToRad(FOV);
		float distance = radius / Mathf.Tan(fovRadians * 0.5f);

		distance *= 1.2f;
		distance = Mathf.Max(distance, radius + 2.0f);

		Vector3 currentPos = GDNode3D.GlobalPosition;
		Vector3 toCamera = currentPos - center;

		Vector3 currentDir =
			toCamera.Length() < 0.1f
				? new Vector3(1, 1, 1).Normalized()
				: toCamera.Normalized();

		Vector3 targetPosition = center + currentDir * distance;

		Transform3D targetTransform =
			new Transform3D(Basis.Identity, targetPosition)
				.LookingAt(center, Vector3.Up);

		Quaternion targetRotation =
			targetTransform.Basis.GetRotationQuaternion();

		for (int i = 0; i < 30; i++)
		{
			GDNode3D.GlobalPosition =
				GDNode3D.GlobalPosition.Lerp(targetPosition, 0.15f);

			Quaternion currentRotation =
				GDNode3D.GlobalBasis.GetRotationQuaternion();

			GDNode3D.GlobalBasis = new Basis(
				currentRotation.Slerp(targetRotation, 0.15f)
			);

			await GDNode3D.ToSignal(
				GDNode3D.GetTree(),
				SceneTree.SignalName.ProcessFrame
			);
		}
	}

	public Vector3 GetPlacementPosition(Instance[]? ignoreList = null)
	{
		if (World.Current == null) throw new InvalidOperationException("World is null");
		Transform3D globalTransform = GetGlobalTransform();
		Vector3 origin = globalTransform.Origin;
		// In GoDot the Z axis points to the Camera
		Vector3 direction = -globalTransform.Basis.Z;

		RayResult? hit = GetPlacementRay(ignoreList);

		if (hit != null)
		{
			return hit.Value.Position;
		}
		else
		{
			return origin + direction * 10f;
		}
	}

	public RayResult? GetPlacementRay(Instance[]? ignoreList = null)
	{
		if (World.Current == null) throw new InvalidOperationException("World is null");
		Transform3D globalTransform = GetGlobalTransform();
		Vector3 origin = globalTransform.Origin;
		// In GoDot the Z axis points to the Camera
		Vector3 direction = -globalTransform.Basis.Z;

		return World.Current.Environment.Raycast(origin, direction, 20, ignoreList);
	}
#endif
}

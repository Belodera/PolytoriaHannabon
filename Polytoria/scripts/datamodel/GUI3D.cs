// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
using Polytoria.Scripting.Datatypes;
using Polytoria.Datamodel.Services;
using Polytoria.Shared;
using System.Collections.Generic;
using System.Linq;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class GUI3D : Dynamic
{
	private const int MaxSurfaceCanvasDimension = 4096;
	private static GUI3D? _keyboardFocusOwner;
	private readonly StandardMaterial3D _material = new();
	private MeshInstance3D _mesh = null!;
	private InputService? _inputOwner;
	private Area3D? _areaSignalOwner;

	private bool _shaded = true;
	private bool _faceCamera = false;
	private bool _transparent = false;
	private Instance? _robloxAdornee;
	private bool _robloxEnabled = true;
	private bool _resetOnSpawn = true;
	private bool _robloxZOrderQueued;
	private int _robloxZIndexBehavior = 1;
	private bool _robloxActive = true;
	private bool _robloxAlwaysOnTop;
	private Vector2 _robloxBillboardSizeRelative = new(4, 1);
	private Vector2 _robloxBillboardSizeOffset;
	private Vector2 _robloxScreenOffset;
	private Vector3 _robloxStudsOffset;
	private Vector3 _robloxExtentsOffset;
	private Vector3 _robloxStudsOffsetWorldSpace;
	private Vector3 _robloxExtentsOffsetWorldSpace;
	private float _robloxZOffset;
	private Instance? _robloxPlayerToHideFrom;
	private Vector2 _robloxCanvasSize = new(800, 600);
	private float _robloxPixelsPerStud = 50f;
	private int _robloxSurfaceSizingMode = 1;
	private Vector2 _lastSurfacePlaneSize;
	private int _robloxSurfaceFace = 5;
	private Vector3 _surfaceFaceNormal = Vector3.Forward;
	private Basis _surfaceFaceRotation = Basis.Identity;
	private float _robloxMaxDistance = -1f;
	private float _robloxToolPunchThroughDistance;
	private Camera3D? _pixelScaleCamera;
	private Vector2 _pixelScaleViewport;
	private Camera3D.ProjectionType _pixelScaleProjection;
	private Camera3D.KeepAspectEnum _pixelScaleKeepAspect;
	private float _pixelScaleFov = float.NaN;
	private float _pixelScaleSize = float.NaN;
	private float _pixelScaleAspectRatio = 1f;
	private float _pixelScaleTanHalfFov;

	[Editable, ScriptLegacyProperty("AutoLocalize"), SyncVar(ServerOnly = true)]
	public bool AutoLocalize
	{
		get => GDNode.AutoTranslateMode != Node.AutoTranslateModeEnum.Disabled;
		set
		{
			GDNode.AutoTranslateMode = value ? Node.AutoTranslateModeEnum.Inherit : Node.AutoTranslateModeEnum.Disabled;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptLegacyProperty("ResetOnSpawn"), SyncVar(ServerOnly = true)]
	public bool ResetOnSpawn
	{
		get => _resetOnSpawn;
		set { if (_resetOnSpawn == value) return; _resetOnSpawn = value; OnPropertyChanged(); }
	}

	[Editable, SyncVar(ServerOnly = true)]
	public int RobloxZIndexBehaviorValue
	{
		get => _robloxZIndexBehavior;
		set
		{
			if (value is not (0 or 1) || value == _robloxZIndexBehavior) return;
			_robloxZIndexBehavior = value;
			QueueRobloxZOrder();
			OnPropertyChanged();
		}
	}

	[ScriptLegacyProperty("ZIndexBehavior")]
	public RobloxEnumItem RobloxZIndexBehavior
	{
		get => new("ZIndexBehavior", _robloxZIndexBehavior == 0 ? "Global" : "Sibling", _robloxZIndexBehavior);
		set => RobloxZIndexBehaviorValue = value.Value;
	}

	internal void QueueRobloxZOrder()
	{
		if (_robloxZOrderQueued || Globals.IsServerBuild || !Globals.UseNodes || RobloxSourceClass != "SurfaceGui") return;
		_robloxZOrderQueued = true;
		Callable.From(UpdateRobloxZOrder).CallDeferred();
	}

	private void UpdateRobloxZOrder()
	{
		_robloxZOrderQueued = false;
		if (IsDeleted || !HasLiveCanvas) return;
		bool global = _robloxZIndexBehavior == 0;
		int index = -4096;
		Stack<UIField> pending = new();
		AddChildren(this);
		while (pending.TryPop(out var child))
		{
			if (child.IsDeleted || !GodotObject.IsInstanceValid(child.NodeControl)) continue;
			child.NodeControl.ZAsRelative = false;
			child.NodeControl.ZIndex = global ? Mathf.Clamp(child.ZIndex, -4096, 4096) : Mathf.Min(4096, index++);
			AddChildren(child);
		}

		void AddChildren(Instance parent)
		{
			foreach (var field in parent.GetChildren().OfType<UIField>().OrderBy(x => x.ZIndex).Reverse())
				pending.Push(field);
		}
	}

	[Editable, ScriptLegacyProperty("Active")]
	public bool RobloxActive
	{
		get => _robloxActive;
		set { _robloxActive = value; if (!value) { ResetMouseCapture(); ClearKeyboardFocusOwnership(); } ApplyAreaInputState(); OnPropertyChanged(); }
	}

	[Editable, ScriptLegacyProperty("Adornee")]
	public Instance? RobloxAdornee
	{
		get => _robloxAdornee;
		set
		{
			_robloxAdornee = value;
			Root?.Input?.InvalidateSurfaceGuiLayers();
			if (RobloxSourceClass == "BillboardGui") FaceCamera = true;
			SetProcess(FaceCamera || (RobloxSourceClass is "BillboardGui" or "SurfaceGui"));
			ApplyRobloxCanvasSize();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptLegacyProperty("Enabled")]
	public bool RobloxEnabled
	{
		get => _robloxEnabled;
		set { _robloxEnabled = value; ApplyRobloxVisibility(); OnPropertyChanged(); }
	}

	[Editable, ScriptLegacyProperty("AlwaysOnTop")]
	public bool RobloxAlwaysOnTop
	{
		get => _robloxAlwaysOnTop;
		set { _robloxAlwaysOnTop = value; _material.NoDepthTest = value; Root?.Input?.InvalidateSurfaceGuiLayers(); Shaded = !value; ApplySurfaceLighting(); OnPropertyChanged(); }
	}

	private float _robloxSurfaceBrightness = 1;
	private float _robloxSurfaceLightInfluence = 1;

	[Editable, ScriptLegacyProperty("Brightness")]
	public float RobloxSurfaceBrightness
	{
		get => _robloxSurfaceBrightness;
		set
		{
			if (!float.IsFinite(value) || value < 0) return;
			_robloxSurfaceBrightness = value;
			ApplySurfaceLighting();
			OnPropertyChanged();
		}
	}

	[Editable, ScriptLegacyProperty("LightInfluence")]
	public float RobloxSurfaceLightInfluence
	{
		get => _robloxSurfaceLightInfluence;
		set
		{
			if (!float.IsFinite(value) || value is < 0 or > 1) return;
			_robloxSurfaceLightInfluence = value;
			ApplySurfaceLighting();
			OnPropertyChanged();
		}
	}

	private void ApplySurfaceLighting()
	{
		if (RobloxSourceClass != "SurfaceGui") return;
		float influence = RobloxAlwaysOnTop ? 0 : RobloxSurfaceLightInfluence;
		float gain = RobloxAlwaysOnTop ? 1 : RobloxSurfaceBrightness;
		_material.ShadingMode = influence == 0 ? BaseMaterial3D.ShadingModeEnum.Unshaded : BaseMaterial3D.ShadingModeEnum.PerPixel;
		float albedo = influence == 0 ? gain : influence;
		_material.AlbedoColor = new Color(albedo, albedo, albedo, 1);
		_material.EmissionEnabled = influence is > 0 and < 1;
		_material.EmissionTexture = _material.EmissionEnabled ? _material.AlbedoTexture : null;
		_material.Emission = Colors.Black;
		_material.EmissionEnergyMultiplier = (1 - influence) * gain;
	}

	[Editable]
	public Vector2 RobloxBillboardSizeRelative
	{
		get => _robloxBillboardSizeRelative;
		set { _robloxBillboardSizeRelative = FiniteOr(value, _robloxBillboardSizeRelative); ApplyRobloxBillboardSize(); OnPropertyChanged(); }
	}
	[Editable]
	public Vector2 RobloxBillboardSizeOffset
	{
		get => _robloxBillboardSizeOffset;
		set { _robloxBillboardSizeOffset = FiniteOr(value, _robloxBillboardSizeOffset); ApplyRobloxBillboardSize(); OnPropertyChanged(); }
	}
	[ScriptLegacyProperty("Size")]
	public RobloxScriptUDim2 RobloxBillboardSize
	{
		get => RobloxScriptUDim2.New(_robloxBillboardSizeRelative.X, (int)_robloxBillboardSizeOffset.X,
			_robloxBillboardSizeRelative.Y, (int)_robloxBillboardSizeOffset.Y);
		set
		{
			RobloxBillboardSizeRelative = new(value.X.Scale, value.Y.Scale);
			RobloxBillboardSizeOffset = new(value.X.Offset, value.Y.Offset);
		}
	}

	[Editable]
	public Vector2 RobloxSizeOffsetNative { get => _robloxScreenOffset; set { _robloxScreenOffset = FiniteOr(value, _robloxScreenOffset); OnPropertyChanged(); } }
	[ScriptLegacyProperty("SizeOffset")]
	public PTVector2 RobloxSizeOffset { get => PTVector2.FromGDClass(_robloxScreenOffset); set => RobloxSizeOffsetNative = new(value.X, value.Y); }

	[Editable]
	public Vector3 RobloxStudsOffsetNative { get => _robloxStudsOffset; set { _robloxStudsOffset = FiniteOr(value, _robloxStudsOffset); OnPropertyChanged(); } }
	[ScriptLegacyProperty("StudsOffset")]
	public PTVector3 RobloxStudsOffset { get => PTVector3.FromGDClass(_robloxStudsOffset); set => RobloxStudsOffsetNative = value.vector; }
	[Editable]
	public Vector3 RobloxExtentsOffsetNative { get => _robloxExtentsOffset; set { _robloxExtentsOffset = FiniteOr(value, _robloxExtentsOffset); OnPropertyChanged(); } }
	[ScriptLegacyProperty("ExtentsOffset")]
	public PTVector3 RobloxExtentsOffset { get => PTVector3.FromGDClass(_robloxExtentsOffset); set => RobloxExtentsOffsetNative = value.vector; }

	[Editable]
	public Vector3 RobloxStudsOffsetWorldSpaceNative
	{
		get => _robloxStudsOffsetWorldSpace;
		set { _robloxStudsOffsetWorldSpace = FiniteOr(value, _robloxStudsOffsetWorldSpace); OnPropertyChanged(); }
	}
	[ScriptLegacyProperty("StudsOffsetWorldSpace")]
	public PTVector3 RobloxStudsOffsetWorldSpace
	{
		get => PTVector3.FromGDClass(_robloxStudsOffsetWorldSpace);
		set => RobloxStudsOffsetWorldSpaceNative = value.vector;
	}

	[Editable]
	public Vector3 RobloxExtentsOffsetWorldSpaceNative
	{
		get => _robloxExtentsOffsetWorldSpace;
		set { _robloxExtentsOffsetWorldSpace = FiniteOr(value, _robloxExtentsOffsetWorldSpace); OnPropertyChanged(); }
	}
	[ScriptLegacyProperty("ExtentsOffsetWorldSpace")]
	public PTVector3 RobloxExtentsOffsetWorldSpace
	{
		get => PTVector3.FromGDClass(_robloxExtentsOffsetWorldSpace);
		set => RobloxExtentsOffsetWorldSpaceNative = value.vector;
	}
	[Editable, ScriptLegacyProperty("PlayerToHideFrom")]
	public Instance? RobloxPlayerToHideFrom { get => _robloxPlayerToHideFrom; set { _robloxPlayerToHideFrom = value; ApplyRobloxVisibility(); OnPropertyChanged(); } }

	[Editable]
	public Vector2 RobloxCanvasSizeNative { get => _robloxCanvasSize; set { _robloxCanvasSize = FiniteOr(value, _robloxCanvasSize).Max(Vector2.One); ApplyRobloxCanvasSize(); OnPropertyChanged(); } }
	[ScriptLegacyProperty("CanvasSize")]
	public PTVector2 RobloxCanvasSize { get => PTVector2.FromGDClass(_robloxCanvasSize); set => RobloxCanvasSizeNative = new(value.X, value.Y); }
	[Editable]
	public float RobloxPixelsPerStudNative { get => _robloxPixelsPerStud; set { _robloxPixelsPerStud = float.IsFinite(value) ? Mathf.Max(0.01f, value) : 50f; _lastSurfacePlaneSize = Vector2.Zero; ApplyRobloxCanvasSize(); OnPropertyChanged(); } }
	[ScriptLegacyProperty("PixelsPerStud")]
	public float RobloxPixelsPerStud { get => RobloxPixelsPerStudNative; set => RobloxPixelsPerStudNative = value; }
	[Editable]
	public int RobloxSurfaceSizingModeValue { get => _robloxSurfaceSizingMode; set { _robloxSurfaceSizingMode = Mathf.Clamp(value, 0, 1); _lastSurfacePlaneSize = Vector2.Zero; ApplyRobloxCanvasSize(); OnPropertyChanged(); } }
	[ScriptLegacyProperty("SizingMode")]
	public RobloxEnumItem RobloxSurfaceSizingMode
	{
		get => new("SurfaceGuiSizingMode", _robloxSurfaceSizingMode == 0 ? "FixedSize" : "PixelsPerStud", _robloxSurfaceSizingMode);
		set => RobloxSurfaceSizingModeValue = value.Value;
	}
	[Editable]
	public float RobloxMaxDistanceNative { get => _robloxMaxDistance; set { _robloxMaxDistance = float.IsFinite(value) ? Mathf.Max(0f, value) : 0f; OnPropertyChanged(); } }
	[ScriptLegacyProperty("MaxDistance")]
	public float RobloxMaxDistance
	{
		get => _robloxMaxDistance >= 0f ? _robloxMaxDistance : RobloxSourceClass == "SurfaceGui" ? 1000f : 0f;
		set => RobloxMaxDistanceNative = value;
	}
	[Editable]
	public int RobloxSurfaceFaceValue { get => _robloxSurfaceFace; set { _robloxSurfaceFace = Mathf.Clamp(value, 0, 5); UpdateSurfaceFaceCache(); _lastSurfacePlaneSize = Vector2.Zero; Root?.Input?.InvalidateSurfaceGuiLayers(); ApplyRobloxCanvasSize(); OnPropertyChanged(); } }
	[ScriptLegacyProperty("Face")]
	public RobloxEnumItem RobloxSurfaceFace
	{
		get => new("NormalId", _robloxSurfaceFace switch { 0 => "Right", 1 => "Top", 2 => "Back", 3 => "Left", 4 => "Bottom", _ => "Front" }, _robloxSurfaceFace);
		set => RobloxSurfaceFaceValue = value.Value;
	}
	[Editable, ScriptLegacyProperty("ToolPunchThroughDistance")]
	public float RobloxToolPunchThroughDistance { get => _robloxToolPunchThroughDistance; set { _robloxToolPunchThroughDistance = float.IsFinite(value) ? Mathf.Max(0, value) : 0f; OnPropertyChanged(); } }

	[Editable, ScriptLegacyProperty("ZOffset")]
	public float RobloxZOffset
	{
		get => _robloxZOffset;
		set
		{
			if (!float.IsFinite(value) || value == _robloxZOffset) return;
			_robloxZOffset = value;
			Root?.Input?.InvalidateSurfaceGuiLayers();
			OnPropertyChanged();
		}
	}

	private static Vector2 FiniteOr(Vector2 value, Vector2 fallback) => new(
		float.IsFinite(value.X) ? value.X : fallback.X,
		float.IsFinite(value.Y) ? value.Y : fallback.Y);

	private static Vector3 FiniteOr(Vector3 value, Vector3 fallback) => new(
		float.IsFinite(value.X) ? value.X : fallback.X,
		float.IsFinite(value.Y) ? value.Y : fallback.Y,
		float.IsFinite(value.Z) ? value.Z : fallback.Z);

	private bool _mouseInArea = false;
	private Vector2? _lastPos;
	private readonly HashSet<MouseButton> _forwardedMouseButtons = [];
	private bool? _lastAreaInputState;
	private bool _hasLookAtPose;
	private Vector3 _lastLookAtTarget;
	private Vector3 _lastLookAtUp;
	private Vector3 _lastLookAtOrigin;

	private SubViewport _subViewport = null!;
	private PlaneMesh _plane = null!;
	private Area3D _area = null!;

	[Editable, ScriptProperty]
	public bool Shaded
	{
		get => _shaded;
		set
		{
			_shaded = value;
			_material.ShadingMode = value ? BaseMaterial3D.ShadingModeEnum.PerPixel : BaseMaterial3D.ShadingModeEnum.Unshaded;
			OnPropertyChanged();
		}
	}


	[Editable, ScriptProperty]
	public bool FaceCamera
	{
		get => _faceCamera;
		set
		{
			_faceCamera = value;
			_material.BillboardMode = value ? BaseMaterial3D.BillboardModeEnum.Enabled : BaseMaterial3D.BillboardModeEnum.Disabled;
			UpdateSize();
			SetProcess(value || (RobloxSourceClass is "BillboardGui" or "SurfaceGui"));
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool Transparent
	{
		get => _transparent;
		set
		{
			_transparent = value;
			ApplyMaterialTransparency();
			_subViewport.TransparentBg = value;
			OnPropertyChanged();
		}
	}

	private void ApplyMaterialTransparency()
	{
		// Surface layers share a plane. Keep them in the alpha pass and leave
		// depth writes disabled while retaining depth tests against world geometry.
		bool surface = RobloxSourceClass == "SurfaceGui";
		_material.Transparency = _transparent || surface ? BaseMaterial3D.TransparencyEnum.Alpha : BaseMaterial3D.TransparencyEnum.Disabled;
		_material.DepthDrawMode = surface ? BaseMaterial3D.DepthDrawModeEnum.Disabled : BaseMaterial3D.DepthDrawModeEnum.OpaqueOnly;
		if (!surface) _material.RenderPriority = 0;
	}

	internal void SetSurfaceRenderPriority(int priority) => _material.RenderPriority = priority;

	[ScriptProperty]
	public Vector2 AbsoluteSize => _subViewport.Size;
	internal bool HasLiveCanvas => !IsDeleted && GodotObject.IsInstanceValid(_subViewport) && !_subViewport.IsQueuedForDeletion();

	public override Node CreateGDNode()
	{
		Node gui3D = Globals.LoadNetworkedObjectScene("GUI3D")!;
		_subViewport = new() { HandleInputLocally = false };
		_area = gui3D.GetNode<Area3D>("Area3D");
		ApplyAreaInputState();
		gui3D.AddChild(_subViewport);
		return gui3D;
	}

	public override void InitGDNode()
	{
		SlotNode = _subViewport;
		base.InitGDNode();
	}

	public override void Init()
	{
		UpdateSurfaceFaceCache();
		_material.Transparency = BaseMaterial3D.TransparencyEnum.Alpha;
		_mesh = GDNode.GetNode<MeshInstance3D>("Mesh");
		_plane = (PlaneMesh)_mesh.Mesh;
		OnNodeSizeChanged(NodeSize);
		_mesh.MaterialOverride = _material;
		_material.AlbedoTexture = _subViewport.GetTexture();

		Shaded = true;
		ApplySurfaceLighting();
		FaceCamera = false;
		Transparent = false;
		FaceCamera = RobloxSourceClass == "BillboardGui";
		ApplyRobloxBillboardSize();
		ApplyRobloxVisibility();

		TransformChanged += UpdateCanvasSize;

		if (!ReferenceEquals(_areaSignalOwner, _area))
		{
			ReleaseAreaSignals();
			_areaSignalOwner = _area;
			_area.MouseEntered += OnAreaMouseEnter;
			_area.MouseExited += OnAreaMouseExit;
		}

		base.Init();
	}

	internal void OnRobloxSourceClassChanged()
	{
		ApplyMaterialTransparency();
		ApplySurfaceLighting();
		if (GodotObject.IsInstanceValid(GDNode3D) && GDNode3D.IsInsideTree())
			BindInputOwner();
		bool billboard = RobloxSourceClass == "BillboardGui";
		_lastAreaInputState = null;
		if (_mesh != null && _plane != null && FaceCamera != billboard)
			FaceCamera = billboard;
		else
			SetProcess(FaceCamera || (RobloxSourceClass is "BillboardGui" or "SurfaceGui"));
		ApplyRobloxBillboardSize();
		ApplyRobloxCanvasSize();
		ApplyRobloxVisibility();
	}

	public override void Ready()
	{
		ApplyRobloxCanvasSize();
		base.Ready();
	}

	private void UpdateCanvasSize() => UpdateCanvasSize(null);

	private void UpdateCanvasSize(Vector2? knownSurfaceFaceSize)
	{
		Vector2I canvasSize;
		if (RobloxSourceClass == "SurfaceGui")
		{
			if (_robloxSurfaceSizingMode == 0)
				canvasSize = ClampCanvasSize(_robloxCanvasSize);
			else if (knownSurfaceFaceSize is Vector2 knownFaceSize)
			{
				_lastSurfacePlaneSize = knownFaceSize;
				canvasSize = ClampCanvasSize(knownFaceSize * _robloxPixelsPerStud);
			}
			else if (ResolveAdorneePart() is not Dynamic surfaceAdornee)
				canvasSize = ClampCanvasSize(_robloxCanvasSize);
			else
			{
				Vector2 faceSize = GetSurfacePlaneSize(surfaceAdornee);
				_lastSurfacePlaneSize = faceSize;
				canvasSize = ClampCanvasSize(faceSize * _robloxPixelsPerStud);
			}
		}
		else canvasSize = ClampCanvasSize(new Vector2(Size.X, Size.Y) * 512f);
		if (_subViewport.Size == canvasSize) return;
		_subViewport.Size = canvasSize;
		RecomputeChildTransforms();
	}

	private static Vector2I ClampCanvasSize(Vector2 requestedSize)
	{
		float width = float.IsFinite(requestedSize.X) ? Mathf.Max(1f, requestedSize.X) : MaxSurfaceCanvasDimension;
		float height = float.IsFinite(requestedSize.Y) ? Mathf.Max(1f, requestedSize.Y) : MaxSurfaceCanvasDimension;
		float scale = Mathf.Min(1f, MaxSurfaceCanvasDimension / Mathf.Max(width, height));
		return new(Mathf.Max(1, Mathf.CeilToInt(width * scale)), Mathf.Max(1, Mathf.CeilToInt(height * scale)));
	}

	private void ApplyRobloxCanvasSize()
	{
		if (_subViewport != null) UpdateCanvasSize();
	}

	private Vector2 GetSurfacePlaneSize(Dynamic adornee) => _robloxSurfaceFace switch
	{
		0 or 3 => new(adornee.Size.Z, adornee.Size.Y),
		1 or 4 => new(adornee.Size.X, adornee.Size.Z),
		_ => new(adornee.Size.X, adornee.Size.Y),
	};

	private void UpdateSurfaceFaceCache()
	{
		(Vector3 normal, Vector3 euler) = _robloxSurfaceFace switch
		{
			0 => (Vector3.Left, new Vector3(0, 90, 0)),
			1 => (Vector3.Up, new Vector3(-90, 0, 0)),
			2 => (Vector3.Back, new Vector3(0, 180, 0)),
			3 => (Vector3.Right, new Vector3(0, -90, 0)),
			4 => (Vector3.Down, new Vector3(90, 0, 0)),
			_ => (Vector3.Forward, Vector3.Zero),
		};
		_surfaceFaceNormal = normal;
		_surfaceFaceRotation = Basis.FromEuler(euler * Mathf.Pi / 180f);
	}

	internal Instance? WorldGuiTarget => _robloxAdornee ?? (Parent is Physical or RobloxAttachment ? Parent : null);

	private Physical? ResolveAdorneePart()
	{
		if (RobloxSourceClass is not ("BillboardGui" or "SurfaceGui")) return null;
		var target = WorldGuiTarget;
		if (target is Physical part) return part;
		if (target is RobloxAttachment { IsDeleted: false } attachment)
			for (var parent = attachment.Parent; parent != null && !parent.IsDeleted; parent = parent.Parent)
				if (parent is Physical host) return host;
		return null;
	}

	public override void PreDelete()
	{
		ReleaseInputOwner();
		ResetMouseCapture();
		ClearKeyboardFocusOwnership();
		ReleaseAreaSignals();
		TransformChanged -= UpdateCanvasSize;
		base.PreDelete();
	}

	public override void EnterTree()
	{
		BindInputOwner();
		base.EnterTree();
	}

	public override void ExitTree()
	{
		ReleaseInputOwner();
		ResetMouseCapture();
		ClearKeyboardFocusOwnership();
		base.ExitTree();
	}

	private void BindInputOwner()
	{
		// Logical templates have no native input surface. The service can also
		// be replaced or removed before its GUI descendants leave the world.
		InputService? input = GodotObject.IsInstanceValid(GDNode3D) ? Root?.Input : null;
		if (input is { IsDeleted: true }) input = null;
		if (!ReferenceEquals(input, _inputOwner))
		{
			ReleaseInputOwner();
			_inputOwner = input;
			if (input != null) input.GodotInputEvent += OnInput;
		}
		input?.SetSurfaceGuiRegistration(this, RobloxSourceClass == "SurfaceGui");
	}

	private void ReleaseInputOwner()
	{
		InputService? input = _inputOwner;
		_inputOwner = null;
		if (input == null) return;
		input.SetSurfaceGuiRegistration(this, false);
		input.GodotInputEvent -= OnInput;
	}

	private void ReleaseAreaSignals()
	{
		Area3D? area = _areaSignalOwner;
		_areaSignalOwner = null;
		if (!GodotObject.IsInstanceValid(area)) return;
		area!.MouseEntered -= OnAreaMouseEnter;
		area.MouseExited -= OnAreaMouseExit;
	}

	public void OnInput(InputEvent @event)
	{
		if (IsDeleted || !HasLiveCanvas) return;
		if (RobloxSourceClass != "SurfaceGui" && _mouseInArea && @event is InputEventMouse mouseEvent)
		{
			if (HandleMouse(mouseEvent)) GDNode.GetViewport().SetInputAsHandled();
		}
		else if (_keyboardFocusOwner == this && _subViewport.GuiGetFocusOwner() != null && @event is not InputEventMouse)
		{
			GDNode.GetViewport().SetInputAsHandled();
			_subViewport.PushInput(@event, true);
			if (GodotObject.IsInstanceValid(_subViewport) && _subViewport.GuiGetFocusOwner() == null) _keyboardFocusOwner = null;
		}
	}

	private bool HandleMouse(InputEventMouse @event)
	{
		Vector3? pre = FindMouse(@event.GlobalPosition);
		if (pre == null) { ResetMouseCapture(); return false; }

		return ForwardMouse(@event, _area.GlobalTransform.AffineInverse() * pre.Value);
	}

	internal bool ForwardSurfaceMouse(InputEventMouse @event, Vector3 localHit)
	{
		if (!HasLiveCanvas) return false;
		if (!_mouseInArea)
		{
			_mouseInArea = true;
			_subViewport.NotifyMouseEntered();
		}
		return ForwardMouse(@event, localHit);
	}

	private bool ForwardMouse(InputEventMouse @event, Vector3 mousePos3D)
	{

		Vector2 mousePos2D = new(mousePos3D.X, mousePos3D.Y);
		Vector2 viewportPos = new(Mathf.Remap(mousePos2D.X, 0.5f, -0.5f, 0, AbsoluteSize.X), Mathf.Remap(mousePos2D.Y, 0.5f, -0.5f, 0, AbsoluteSize.Y));

		// InputEvent is shared by every GodotInputEvent subscriber. Never rewrite
		// the screen-space event in place or later listeners see GUI-local pixels.
		using var localEvent = (InputEventMouse)@event.Duplicate();
		@event = localEvent;
		@event.Position = viewportPos;
		@event.GlobalPosition = viewportPos;

		if (_lastPos == null)
		{
			_lastPos = viewportPos;
		}

		if (@event is InputEventMouseMotion em)
		{
			em.Relative = viewportPos - _lastPos.Value;
		}

		_lastPos = viewportPos;
		if (@event is InputEventMouseButton buttonEvent)
		{
			if (buttonEvent.Pressed)
			{
				_forwardedMouseButtons.Add(buttonEvent.ButtonIndex);
			}
			else _forwardedMouseButtons.Remove(buttonEvent.ButtonIndex);
		}
		_subViewport.PushInput(@event, true);
		if (@event is InputEventMouseButton { Pressed: true } && GodotObject.IsInstanceValid(_subViewport))
			_keyboardFocusOwner = _subViewport.GuiGetFocusOwner() != null ? this : null;
		return true;
	}

	private void OnAreaMouseEnter()
	{
		if (RobloxSourceClass == "SurfaceGui") return;
		_mouseInArea = _robloxEnabled && _robloxActive && GDNode3D.Visible;
		if (_mouseInArea) _subViewport.NotifyMouseEntered();
	}

	private void OnAreaMouseExit()
	{
		if (RobloxSourceClass != "SurfaceGui") ResetMouseCapture();
	}

	private void ApplyAreaInputState()
	{
		if (_area == null) return;
		bool canReceiveInput = _robloxEnabled && _robloxActive && (GDNode3D == null || GDNode3D.Visible);
		if (_lastAreaInputState == canReceiveInput) return;
		_lastAreaInputState = canReceiveInput;
		_area.InputRayPickable = canReceiveInput && RobloxSourceClass != "SurfaceGui";
		// Disabled or inactive 3D GUI should neither receive clicks nor block a
		// second GUI behind it in FindMouse's direct-space query.
		_area.CollisionLayer = canReceiveInput && RobloxSourceClass != "SurfaceGui" ? 1u : 0u;
	}

	internal void ResetMouseCapture()
	{
		if (HasLiveCanvas && (_mouseInArea || _forwardedMouseButtons.Count > 0))
		{
			// Deliver an out-of-bounds motion so Controls emit MouseExited, then
			// release any button whose up event was lost while leaving the 3D plane.
			Vector2 outside = new(-1f, -1f);
			_subViewport.PushInput(new InputEventMouseMotion { Position = outside, GlobalPosition = outside }, true);
			foreach (MouseButton button in _forwardedMouseButtons)
				_subViewport.PushInput(new InputEventMouseButton { ButtonIndex = button, Pressed = false, Position = outside, GlobalPosition = outside }, true);
			_subViewport.NotifyMouseExited();
		}
		_forwardedMouseButtons.Clear();
		_mouseInArea = false;
		_lastPos = null;
	}

	private void ClearKeyboardFocusOwnership()
	{
		if (_keyboardFocusOwner == this) _keyboardFocusOwner = null;
	}

	protected void RecomputeChildTransforms()
	{
		foreach (Instance item in GetChildren())
		{
			if (item is UIField uifield)
			{
				uifield.RecomputeTransform();
			}
		}
	}

	// https://github.com/godotengine/godot-demo-projects/blob/3.5-9e68af3/viewport/gui_in_3d/gui_3d.gd#L61
	private Vector3? FindMouse(Vector2 globalPosition)
	{
		Camera3D? camera = Globals.Singleton.GetViewport().GetCamera3D();
		if (camera == null || !camera.IsInsideTree()) return null;
		Vector3 from = camera.ProjectRayOrigin(globalPosition);
		float dist = FindFurtherDistanceTo(camera.GlobalPosition);
		Vector3 to = from + camera.ProjectRayNormal(globalPosition) * dist;

		PhysicsDirectSpaceState3D spaceState = Root.World3D.DirectSpaceState;
		PhysicsRayQueryParameters3D query = PhysicsRayQueryParameters3D.Create(from, to);
		// GUI3D planes sit on top of their adornee. Exclude that geometry, but let
		// other world bodies occlude the GUI unless it is explicitly AlwaysOnTop.
		query.CollisionMask = uint.MaxValue;
		query.CollideWithAreas = true;
		query.CollideWithBodies = !_robloxAlwaysOnTop;
		if (!_robloxAlwaysOnTop && ResolveAdorneePart() is Physical adornee &&
			adornee.GDNode3D is CollisionObject3D adorneeCollider && adorneeCollider.IsInsideTree())
		{
			Godot.Collections.Array<Rid> excluded = [];
			excluded.Add(adorneeCollider.GetRid());
			query.Exclude = excluded;
		}

		Godot.Collections.Dictionary result = spaceState.IntersectRay(query);

		if (result.Count > 0)
		{
			if (result["collider"].AsGodotObject() != _area) return null;
			return (Vector3)result["position"];
		}
		else
		{
			return null;
		}
	}

	private float FindFurtherDistanceTo(Vector3 origin)
	{
		List<Vector3> edges =
		[
			_area.ToGlobal(new Vector3(Size.X / 2, Size.Y / 2, 0)),
			_area.ToGlobal(new Vector3(Size.X / 2, -Size.Y / 2, 0)),
			_area.ToGlobal(new Vector3(-Size.X / 2, Size.Y / 2, 0)),
			_area.ToGlobal(new Vector3(-Size.X / 2, -Size.Y / 2, 0))
		];

		// Get the furthest distance between the camera and collision to avoid raycasting too far or too short
		float farDist = 0;
		float tempDist;

		foreach (Vector3 edge in edges)
		{
			tempDist = origin.DistanceTo(edge);
			if (tempDist > farDist)
			{
				farDist = tempDist;
			}
		}

		return farDist;
	}

	internal override void OnNodeSizeChanged(Vector3 newSize)
	{
		// Source properties may be assigned after native construction but
		// before parenting initializes the cached scene components.
		if (GodotObject.IsInstanceValid(_mesh)) _mesh.Scale = newSize;
		if (GodotObject.IsInstanceValid(_area)) _area.Scale = newSize;
		base.OnNodeSizeChanged(newSize);
	}

	private void UpdateSize()
	{
		// Dynamic.Size scales the mesh instance; scaling PlaneMesh.Size as well
		// made a size change apply twice, especially when toggling FaceCamera.
		_plane.Size = Vector2.One;
	}

	private void ApplyRobloxBillboardSize()
	{
		if (GDNode3D == null) return;
		ApplyRobloxBillboardSize(null, GDNode3D.IsInsideTree() ? GDNode3D.GlobalPosition : Vector3.Zero);
	}

	private void ApplyRobloxBillboardSize(Camera3D? camera, Vector3 anchor)
	{
		float worldUnitsPerPixel = camera == null ? 0f : GetWorldUnitsPerPixel(camera, anchor);
		float width = Mathf.Max(.01f, _robloxBillboardSizeRelative.X + _robloxBillboardSizeOffset.X * worldUnitsPerPixel);
		float height = Mathf.Max(.01f, _robloxBillboardSizeRelative.Y + _robloxBillboardSizeOffset.Y * worldUnitsPerPixel);
		Vector3 size = new(width, height, Mathf.Max(.01f, NodeSize.Z));
		if (!NodeSize.IsEqualApprox(size)) NodeSize = size;
	}

	private float GetWorldUnitsPerPixel(Camera3D camera, Vector3 anchor)
	{
		Vector2 viewportSize = camera.GetViewport().GetVisibleRect().Size;
		float viewportHeight = Mathf.Max(1f, viewportSize.Y);
		if (!ReferenceEquals(_pixelScaleCamera, camera) || _pixelScaleViewport != viewportSize
			|| _pixelScaleProjection != camera.Projection || _pixelScaleKeepAspect != camera.KeepAspect
			|| _pixelScaleFov != camera.Fov || _pixelScaleSize != camera.Size)
		{
			_pixelScaleCamera = camera;
			_pixelScaleViewport = viewportSize;
			_pixelScaleProjection = camera.Projection;
			_pixelScaleKeepAspect = camera.KeepAspect;
			_pixelScaleFov = camera.Fov;
			_pixelScaleSize = camera.Size;
			_pixelScaleAspectRatio = Mathf.Max(1f, viewportSize.X) / viewportHeight;
			_pixelScaleTanHalfFov = Mathf.Tan(Mathf.DegToRad(camera.Fov * 0.5f));
		}
		float aspectRatio = _pixelScaleAspectRatio;
		bool keepWidth = _pixelScaleKeepAspect == Camera3D.KeepAspectEnum.Width;
		if (camera.Projection == Camera3D.ProjectionType.Orthogonal)
			return (keepWidth ? camera.Size / aspectRatio : camera.Size) / viewportHeight;
		float verticalTanHalfFov = _pixelScaleTanHalfFov / (keepWidth ? aspectRatio : 1f);
		return 2f * camera.GlobalPosition.DistanceTo(anchor) * verticalTanHalfFov / viewportHeight;
	}

	public override void Process(double delta)
	{
		base.Process(delta);
		// Globals processes a snapshot: another callback can destroy this GUI
		// before its turn, leaving a managed wrapper for a freed Godot node.
		if (IsDeleted || !GodotObject.IsInstanceValid(GDNode3D) || GDNode3D.IsQueuedForDeletion() || !GDNode3D.IsInsideTree()) return;
		if (!GodotObject.IsInstanceValid(_area) || _area.IsQueuedForDeletion()) return;
		Camera3D? cam = Globals.Singleton.GetViewport().GetCamera3D();
		Physical? dynamicAdornee = ResolveAdorneePart();
		bool adorneeReady = TryGetAdorneeFrame(dynamicAdornee, out var frame);
		ApplyRobloxVisibility(cam, adorneeReady, frame.Origin);
		if (RobloxSourceClass == "SurfaceGui") Root.Input.UpdateSurfaceGuiLayers();
		if (!adorneeReady) dynamicAdornee = null;
		Vector2 surfacePlaneSize = RobloxSourceClass == "SurfaceGui" && dynamicAdornee != null
			? GetSurfacePlaneSize(dynamicAdornee)
			: Vector2.Zero;
		if (cam != null && RobloxSourceClass == "BillboardGui" && adorneeReady)
		{
			ApplyRobloxBillboardSize(cam, frame.Origin);
		}
		if (surfacePlaneSize != Vector2.Zero && _robloxSurfaceSizingMode != 0 && _lastSurfacePlaneSize != surfacePlaneSize)
			UpdateCanvasSize(surfacePlaneSize);
		if (dynamicAdornee is Dynamic adornee)
		{
			Vector3 position = frame.Origin;
			Basis partBasis = adornee.GDNode3D.GlobalBasis.Orthonormalized();
			Vector3 halfSize = adornee.Size.Abs() * 0.5f;
			if (RobloxSourceClass == "SurfaceGui")
			{
				// `Size` is already the world-space extent. Transforming that half-size
				// through the adornee's scaled basis applies the size a second time.
				// Use its orthonormal axes with the world extents to land exactly on the
				// selected face, regardless of part scale.
				if (WorldGuiTarget is Physical) position += frame.Basis * (_surfaceFaceNormal * halfSize);
				Basis faceBasis = frame.Basis * _surfaceFaceRotation;
				if (GDNode3D.GlobalBasis != faceBasis) GDNode3D.GlobalBasis = faceBasis;
				Vector3 guiSize = new(Mathf.Max(.01f, surfacePlaneSize.X), Mathf.Max(.01f, surfacePlaneSize.Y), Mathf.Max(.01f, Size.Z));
				if (Size != guiSize) Size = guiSize;
			}
			else
			{
				position += RobloxCFrame.ToGodot(_robloxStudsOffsetWorldSpace);
				position += RobloxCFrame.ToGodot(_robloxExtentsOffsetWorldSpace * ProjectHalfExtents(partBasis, halfSize));
			}
			if (cam != null && (RobloxSourceClass == "BillboardGui" || _robloxScreenOffset != Vector2.Zero))
			{
				Basis cameraBasis = cam.GlobalBasis.Orthonormalized();
				if (RobloxSourceClass == "BillboardGui")
				{
					// Billboard offsets use camera axes. ExtentsOffset is measured
					// in half-dimensions of the camera-aligned Adornee bounds.
					Vector3 extents = ProjectHalfExtents(cameraBasis.Transposed() * partBasis, halfSize);
					position += cameraBasis * RobloxCFrame.ToGodot(_robloxStudsOffset);
					position += cameraBasis * RobloxCFrame.ToGodot(_robloxExtentsOffset * extents);
					float worldUnitsPerPixel = GetWorldUnitsPerPixel(cam, position);
					position += cameraBasis.X * (_robloxScreenOffset.X * worldUnitsPerPixel);
					position -= cameraBasis.Y * (_robloxScreenOffset.Y * worldUnitsPerPixel);
				}
				else if (_robloxScreenOffset != Vector2.Zero)
				{
					float worldUnitsPerPixel = GetWorldUnitsPerPixel(cam, position);
					position += cameraBasis.X * (_robloxScreenOffset.X * worldUnitsPerPixel);
					position -= cameraBasis.Y * (_robloxScreenOffset.Y * worldUnitsPerPixel);
				}
			}
			if (GDNode3D.GlobalPosition != position) GDNode3D.GlobalPosition = position;
		}

		if (FaceCamera && cam != null)
		{
			Vector3 target = cam.GlobalPosition;
			Vector3 up = cam.GlobalBasis.Y;
			Vector3 origin = _area.GlobalPosition;
			if (!_hasLookAtPose || _lastLookAtTarget != target || _lastLookAtUp != up || _lastLookAtOrigin != origin)
			{
				_area.LookAt(target, up);
				_lastLookAtTarget = target;
				_lastLookAtUp = up;
				_lastLookAtOrigin = origin;
				_hasLookAtPose = true;
			}
		}
		else
		{
			if (_area.Rotation != Vector3.Zero) _area.Rotation = Vector3.Zero;
			_hasLookAtPose = false;
		}
	}

	private static Vector3 ProjectHalfExtents(Basis basis, Vector3 halfSize) =>
		basis.X.Abs() * halfSize.X + basis.Y.Abs() * halfSize.Y + basis.Z.Abs() * halfSize.Z;

	private void ApplyRobloxVisibility()
	{
		bool ready = TryGetAdorneeFrame(ResolveAdorneePart(), out var frame);
		ApplyRobloxVisibility(null, ready, frame.Origin);
	}

	private void ApplyRobloxVisibility(Camera3D? camera, bool adorneeReady, Vector3 anchor)
	{
		if (IsDeleted || !GodotObject.IsInstanceValid(GDNode3D) || GDNode3D.IsQueuedForDeletion()) return;
		bool hiddenForPlayer = _robloxPlayerToHideFrom != null && _robloxPlayerToHideFrom == Root.Players.LocalPlayer;
		bool requiresAdornee = RobloxSourceClass is "BillboardGui" or "SurfaceGui";
		bool adorneeAvailable = !requiresAdornee || adorneeReady;
		float maxDistance = RobloxMaxDistance;
		bool withinDistance = maxDistance <= 0f || camera == null || !requiresAdornee ||
			camera.GlobalPosition.DistanceSquaredTo(anchor) <= maxDistance * maxDistance;
		bool visible = _robloxEnabled && !hiddenForPlayer && adorneeAvailable && withinDistance;
		if (GDNode3D.Visible && !visible)
		{
			ResetMouseCapture();
			ClearKeyboardFocusOwnership();
		}
		if (GDNode3D.Visible != visible) GDNode3D.Visible = visible;
		ApplyAreaInputState();
	}

	private bool TryGetAdorneeFrame(Physical? adornee, out Transform3D frame)
	{
		frame = Transform3D.Identity;
		if (adornee == null || adornee.IsDeleted || !GodotObject.IsInstanceValid(adornee.GDNode3D)
			|| adornee.GDNode3D.IsQueuedForDeletion() || !adornee.GDNode3D.IsInsideTree()) return false;
		if (WorldGuiTarget is RobloxAttachment attachment)
		{
			if (!GodotObject.IsInstanceValid(attachment.GDNode) || !attachment.GDNode.IsInsideTree()) return false;
			frame = attachment.WorldCFrame.ToGodot();
		}
		else frame = new(adornee.GDNode3D.GlobalBasis.Orthonormalized(), adornee.GDNode3D.GlobalPosition);
		return frame.Origin.IsFinite() && frame.Basis.IsFinite();
	}

	internal bool TrySurfaceMouseHit(Vector3 origin, Vector3 direction, out float distance, out Vector3 localHit)
	{
		distance = 0;
		localHit = default;
		if (!_robloxEnabled || !_robloxActive || !HasLiveCanvas || !GDNode3D.IsInsideTree()
			|| !GDNode3D.IsVisibleInTree() || ResolveAdorneePart() is not Physical { CanQuery: true } host
			|| !TryGetAdorneeFrame(host, out _)) return false;
		var transform = _area.GlobalTransform;
		float determinant = transform.Basis.Determinant();
		if (!float.IsFinite(determinant) || Mathf.Abs(determinant) < 1e-8f) return false;
		var inverse = transform.AffineInverse();
		Vector3 localDirection = inverse.Basis * direction;
		if (localDirection.Z <= 1e-6f) return false;
		Vector3 localOrigin = inverse * origin;
		distance = -localOrigin.Z / localDirection.Z;
		if (!float.IsFinite(distance) || distance <= 0) return false;
		localHit = localOrigin + distance * localDirection;
		if (Mathf.Abs(localHit.X) > 0.5f || Mathf.Abs(localHit.Y) > 0.5f) return false;
		if (_robloxAlwaysOnTop || distance <= .001f) return true;

		using var query = PhysicsRayQueryParameters3D.Create(origin, origin + direction * (distance - .001f));
		if (host.GDNode3D is CollisionObject3D collider) query.Exclude = [collider.GetRid()];
		return _area.GetWorld3D().DirectSpaceState.IntersectRay(query).Count == 0;
	}
}

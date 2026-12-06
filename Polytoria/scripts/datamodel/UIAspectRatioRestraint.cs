using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;

namespace Polytoria.Datamodel;

[Instantiable]
public partial class UIAspectRatioRestraint : Instance
{
	private DominantAxisEnum _dominantAxis = default;
	private AspectRatioScaleTypeEnum _scaleType = default;
	private float _aspectRatio = 1;
	private UIField? oldParent = null;

	[Editable, ScriptProperty, ScriptLegacyProperty("DominantAxis")]
	public DominantAxisEnum DominantAxis
	{
		get => _dominantAxis;
		set
		{
			_dominantAxis = value;
			OnPropertyChanged();
			UpdateParentSize();
		}
	}

	[Editable, ScriptLegacyProperty("AspectType")]
	public RobloxEnumItem RobloxAspectType
	{
		get => ScaleType == AspectRatioScaleTypeEnum.FitContainer
			? new("AspectType", "ScaleWithParentSize", 1)
			: new("AspectType", "FitWithinMaxSize", 0);
		set
		{
			ScaleType = value?.Name.Equals("ScaleWithParentSize", System.StringComparison.OrdinalIgnoreCase) == true
				? AspectRatioScaleTypeEnum.FitContainer
				: AspectRatioScaleTypeEnum.FitMaxSize;
		}
	}
	[Editable, ScriptProperty]
	public AspectRatioScaleTypeEnum ScaleType
	{
		get => _scaleType;
		set
		{
			_scaleType = value;
			OnPropertyChanged();
			UpdateParentSize();
		}
	}
	[Editable, ScriptProperty]
	public float AspectRatio
	{
		get => _aspectRatio;
		set
		{
			if (!float.IsFinite(value) || value <= 0 || value == _aspectRatio) return;
			_aspectRatio = value;
			UpdateParentSize();
			OnPropertyChanged();
		}
	}

	private void UpdateParentSize()
	{
		if (Parent is not UIField field || field.NodeControl == null) return;
		field.RecomputeTransform();
	}

	public override void EnterTree()
	{
		UpdateParentSize();
		if (oldParent == null && Parent is UIField parentField)
		{
			oldParent = parentField;
		}
		base.EnterTree();
	}


	public override void PostReparent()
	{
		if (oldParent is UIField field && field.NodeControl != null)
		{
			field.RecomputeTransform();
		}
		oldParent = Parent as UIField;
		base.PostReparent();
	}
}

[ScriptEnum]
public enum DominantAxisEnum
{
	Width = 0,
	Height = 1
}
[ScriptEnum]
public enum AspectRatioScaleTypeEnum
{
	FitContainer = 0,
	FitMaxSize = 1,
	NoLimit = 2
}

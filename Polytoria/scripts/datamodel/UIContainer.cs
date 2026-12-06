// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Polytoria.Attributes;
using Godot;
using System.Linq;

namespace Polytoria.Datamodel;

[Abstract]
public partial class UIContainer : UIField
{
	private bool _layoutOrderQueued;

	internal void QueueChildLayoutOrder()
	{
		if (_layoutOrderQueued || !GodotObject.IsInstanceValid(NodeControl) || NodeControl is not Container) return;
		_layoutOrderQueued = true;
		Callable.From(ApplyChildLayoutOrder).CallDeferred();
	}

	private void ApplyChildLayoutOrder()
	{
		_layoutOrderQueued = false;
		if (IsDeleted || !GodotObject.IsInstanceValid(NodeControl) || NodeControl is not Container layout) return;

		var ordered = GetChildren().OfType<UIField>()
			.Where(child => !child.IsDeleted && GodotObject.IsInstanceValid(child.NodeControl) && child.NodeControl.GetParent() == layout)
			.OrderBy(child => child.LayoutOrder).ToArray();
		if (ordered.Length < 2) return;
		var slots = ordered.Select(child => child.NodeControl.GetIndex()).Order().ToArray();
		for (int index = 0; index < ordered.Length; index++)
			if (ordered[index].NodeControl.GetIndex() != slots[index])
				layout.MoveChild(ordered[index].NodeControl, slots[index]);
	}
}

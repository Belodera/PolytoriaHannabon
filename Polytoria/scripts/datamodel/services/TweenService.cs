// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Enums;
using Polytoria.Scripting;
using Polytoria.Scripting.Datatypes;
using Polytoria.Utils;
using System;
using System.Collections.Generic;
using System.Linq;
using Polytoria.Compatibility.Roblox;

namespace Polytoria.Datamodel.Services;

[Static("TweenInfo"), ExplorerExclude, SaveIgnore]
public sealed class RobloxTweenInfo : IScriptObject
{
	[ScriptProperty] public float Time { get; private set; } = 1;
	[ScriptProperty] public RobloxEnumItem EasingStyle { get; private set; } = new("EasingStyle", "Quad", 3);
	[ScriptProperty] public RobloxEnumItem EasingDirection { get; private set; } = new("EasingDirection", "Out", 1);
	[ScriptProperty] public int RepeatCount { get; private set; }
	[ScriptProperty] public bool Reverses { get; private set; }
	[ScriptProperty] public float DelayTime { get; private set; }

	[ScriptMethod]
	public static RobloxTweenInfo New(float time = 1, RobloxEnumItem? easingStyle = null, RobloxEnumItem? easingDirection = null,
		int repeatCount = 0, bool reverses = false, float delayTime = 0)
	{
		if (!float.IsFinite(time) || time < 0) throw new ArgumentOutOfRangeException(nameof(time), "Tween time must be finite and non-negative");
		if (!float.IsFinite(delayTime) || delayTime < 0) throw new ArgumentOutOfRangeException(nameof(delayTime), "Tween delay must be finite and non-negative");
		if (easingStyle != null && !string.Equals(easingStyle.EnumType, "EasingStyle", StringComparison.Ordinal))
			throw new ArgumentException("TweenInfo easing style must be an Enum.EasingStyle item", nameof(easingStyle));
		if (easingDirection != null && !string.Equals(easingDirection.EnumType, "EasingDirection", StringComparison.Ordinal))
			throw new ArgumentException("TweenInfo easing direction must be an Enum.EasingDirection item", nameof(easingDirection));
		if (repeatCount < -1) throw new ArgumentOutOfRangeException(nameof(repeatCount), "Tween repeat count must be -1 or greater");
		if (repeatCount == -1 && time == 0 && delayTime == 0)
			throw new ArgumentException("An infinite tween needs a positive time or delay");
		return new() { Time = time, EasingStyle = easingStyle ?? new("EasingStyle", "Quad", 3),
			EasingDirection = easingDirection ?? new("EasingDirection", "Out", 1), RepeatCount = repeatCount,
			Reverses = reverses, DelayTime = delayTime };
	}
}

[Static("Tween"), ExplorerExclude, SaveIgnore]
public sealed partial class TweenService : Instance
{
	private readonly Dictionary<int, WeakReference<Tween>> _legacyTweenIDs = [];
	private readonly Dictionary<(Instance Instance, string Property), int> _legacyPropertyOwners = [];
	private readonly Dictionary<int, (Instance Instance, string Property)> _legacyTweenProperties = [];
	private int _tweenCount = 0;
	private readonly List<TweenObject> _robloxTweens = [];
	private readonly Dictionary<(Instance Instance, string Property), TweenObject> _propertyOwners = [];

	public override void Init()
	{
		base.Init();
		SetProcess(true);
	}

	public override void Process(double delta)
	{
		base.Process(delta);
		// Tween callbacks may create more tweens. Match the old snapshot behavior
		// (new tweens begin advancing next frame) without allocating an array every frame.
		int activeCount = _robloxTweens.Count;
		for (int i = 0; i < activeCount; i++) _robloxTweens[i].AdvanceRoblox(delta);
		for (int i = activeCount - 1; i >= 0; i--)
		{
			RobloxTweenState? state = _robloxTweens[i].RobloxState;
			if (state is null || state.IsTerminal) _robloxTweens.RemoveAt(i);
		}
	}

	private void CleanupTweens()
	{
		List<int> dead = [];

		foreach (var (twid, twr) in _legacyTweenIDs)
		{
			if (!twr.TryGetTarget(out _))
			{
				dead.Add(twid);
			}
		}

		foreach (int id in dead)
		{
			_legacyTweenIDs.Remove(id);
			ReleaseLegacyProperty(id);
		}
	}

	[ScriptMethod]
	public TweenObject NewTween()
	{
		TweenObject tween = new()
		{
			tween = GDNode.CreateTween()
		};
		tween.Init();
		return tween;
	}

	/// <summary>Creates a Roblox-shaped tween over the explicitly supported scalar, vector, color, position, rotation and size properties.</summary>
	[ScriptMethod("Create", ConvertParamsToGD = false)]
	public TweenObject CreateRobloxTween(Instance instance, RobloxTweenInfo info, object goals)
	{
		ArgumentNullException.ThrowIfNull(instance);
		ArgumentNullException.ThrowIfNull(info);
		ArgumentNullException.ThrowIfNull(goals);
		if (!float.IsFinite(info.Time)) throw new ArgumentOutOfRangeException(nameof(info), "Tween time must be finite");
		TweenTransitionEnum transition = ResolveTransition(info.EasingStyle);
		TweenDirectionEnum direction = ResolveDirection(info.EasingDirection);
		if (!float.IsFinite(info.DelayTime)) throw new ArgumentOutOfRangeException(nameof(info), "Tween delay must be finite");
		List<RobloxTweenTrack> validatedGoals = [];
		foreach ((object key, object value) in ReadGoals(goals))
		{
			if (key is not string propertyName)
				throw new ArgumentException("Tween goal keys must be property names", nameof(goals));
			RobloxTweenTrack? track = CreateTrack(instance, propertyName, value);
			if (track is null)
				throw new NotSupportedException($"TweenService:Create does not support {instance.ClassName}.{propertyName} with this value type");
			validatedGoals.Add(track);
		}
		if (validatedGoals.Count == 0) throw new ArgumentException("Tween goals must contain at least one supported property", nameof(goals));
		TweenObject result = new();
		result.ConfigureRoblox(this, instance, info, transition, direction, validatedGoals.ToArray());
		return result;
	}

	private static IEnumerable<(object Key, object Value)> ReadGoals(object goals)
	{
		if (goals is ScriptSharedTable shared)
		{
			foreach ((object key, object value) in shared.SharedDict) yield return (key, value);
			yield break;
		}
		if (goals is IDictionary<object, object?> objectMap)
		{
			foreach ((object key, object? value) in objectMap)
				yield return (key, value ?? throw new ArgumentException($"Tween goal '{key}' cannot be nil", nameof(goals)));
			yield break;
		}
		if (goals is IDictionary<string, object?> stringMap)
		{
			foreach ((string key, object? value) in stringMap)
				yield return (key, value ?? throw new ArgumentException($"Tween goal '{key}' cannot be nil", nameof(goals)));
			yield break;
		}
		throw new ArgumentException("Tween goals must be a property table", nameof(goals));
	}

	[ScriptMethod("GetValue", ConvertParamsToGD = false)]
	public float GetValue(float alpha, RobloxEnumItem easingStyle, RobloxEnumItem easingDirection)
	{
		if (!float.IsFinite(alpha)) throw new ArgumentOutOfRangeException(nameof(alpha), "Tween alpha must be finite");
		TweenTransitionEnum transition = ResolveTransition(easingStyle);
		TweenDirectionEnum direction = ResolveDirection(easingDirection);
		return Evaluate(alpha, transition, direction);
	}

	[ScriptMethod("SmoothDamp", ConvertParamsToGD = false)]
	public object?[] SmoothDamp(object current, object target, object velocity, float smoothTime, float? maxSpeed = null, float? deltaTime = null)
	{
		if (!float.IsFinite(smoothTime) || smoothTime < 0) throw new ArgumentOutOfRangeException(nameof(smoothTime), "smoothTime must be finite and non-negative");
		float dt = deltaTime ?? (float)GDNode.GetProcessDeltaTime();
		float speed = maxSpeed ?? float.PositiveInfinity;
		if (!float.IsFinite(dt) || dt < 0 || float.IsNaN(speed) || speed < 0)
			throw new ArgumentOutOfRangeException(nameof(deltaTime), "deltaTime and maxSpeed must be non-negative");
		static bool IsFiniteValue(object value) => value switch
		{
			float v => float.IsFinite(v), double v => double.IsFinite(v),
			PTVector2 v => ((Vector2)v.ToGDClass()).IsFinite(), PTVector3 v => ((Vector3)v.ToGDClass()).IsFinite(),
			RobloxCFrame v => v.Value.Origin.IsFinite() && v.Value.Basis.X.IsFinite() && v.Value.Basis.Y.IsFinite() && v.Value.Basis.Z.IsFinite(),
			_ => true,
		};
		if (!IsFiniteValue(current) || !IsFiniteValue(target) || !IsFiniteValue(velocity))
			throw new ArgumentException("SmoothDamp values must be finite");
		if (smoothTime > 0f && dt == 0f &&
			(current is float && target is float && velocity is float ||
			 current is double && target is double && velocity is double ||
			 current is PTVector2 && target is PTVector2 && velocity is PTVector2 ||
			 current is PTVector3 && target is PTVector3 && velocity is PTVector3 ||
			 current is RobloxCFrame && target is RobloxCFrame && velocity is RobloxCFrame))
			return [current, velocity];
		if (smoothTime < 0.000001f)
		{
			if (current is float && target is float zeroTargetFloat && velocity is float) return [zeroTargetFloat, 0f];
			if (current is double && target is double zeroTargetDouble && velocity is double) return [zeroTargetDouble, 0d];
			if (current is PTVector2 && target is PTVector2 zeroTarget2 && velocity is PTVector2)
				return [zeroTarget2, PTVector2.FromGDClass(Vector2.Zero)];
			if (current is PTVector3 && target is PTVector3 zeroTarget3 && velocity is PTVector3)
				return [zeroTarget3, PTVector3.FromGDClass(Vector3.Zero)];
			if (current is RobloxCFrame && target is RobloxCFrame zeroTargetFrame && velocity is RobloxCFrame)
				return [zeroTargetFrame, new RobloxCFrame { Value = new Transform3D(Basis.Identity, Vector3.Zero) }];
		}
		if (current is float currentFloat && target is float targetFloat && velocity is float velocityFloat)
		{
			if (!float.IsFinite(currentFloat) || !float.IsFinite(targetFloat) || !float.IsFinite(velocityFloat))
				throw new ArgumentException("SmoothDamp values must be finite");
			(float value, float nextVelocity) = SmoothDampScalar(currentFloat, targetFloat, velocityFloat, smoothTime, speed, dt);
			return [value, nextVelocity];
		}
		if (current is double currentDouble && target is double targetDouble && velocity is double velocityDouble)
		{
			if (!double.IsFinite(currentDouble) || !double.IsFinite(targetDouble) || !double.IsFinite(velocityDouble))
				throw new ArgumentException("SmoothDamp values must be finite");
			(double value, double nextVelocity) = SmoothDampDouble(currentDouble, targetDouble, velocityDouble, smoothTime, speed, dt);
			return [value, nextVelocity];
		}
		if (current is PTVector2 current2 && target is PTVector2 target2 && velocity is PTVector2 velocity2)
		{
			Vector2 c = (Vector2)current2.ToGDClass(), t = (Vector2)target2.ToGDClass(), v = (Vector2)velocity2.ToGDClass();
			if (!c.IsFinite() || !t.IsFinite() || !v.IsFinite()) throw new ArgumentException("SmoothDamp values must be finite");
			(Vector2 value, Vector2 nextVelocity) = SmoothDampVector(c, t, v, smoothTime, speed, dt);
			return [PTVector2.FromGDClass(value), PTVector2.FromGDClass(nextVelocity)];
		}
		if (current is PTVector3 current3 && target is PTVector3 target3 && velocity is PTVector3 velocity3)
		{
			Vector3 c = (Vector3)current3.ToGDClass(), t = (Vector3)target3.ToGDClass(), v = (Vector3)velocity3.ToGDClass();
			if (!c.IsFinite() || !t.IsFinite() || !v.IsFinite()) throw new ArgumentException("SmoothDamp values must be finite");
			(Vector3 value, Vector3 nextVelocity) = SmoothDampVector(c, t, v, smoothTime, speed, dt);
			return [PTVector3.FromGDClass(value), PTVector3.FromGDClass(nextVelocity)];
		}
		if (current is RobloxCFrame currentFrame && target is RobloxCFrame targetFrame && velocity is RobloxCFrame velocityFrame)
		{
			(Vector3 position, Vector3 nextVelocity) = SmoothDampVector(
				currentFrame.Value.Origin, targetFrame.Value.Origin, velocityFrame.Value.Origin, smoothTime, speed, dt);
			float rotationAlpha = 0f;
			if (dt > 0f)
			{
				float omega = 2f / smoothTime;
				float x = omega * dt;
				float decay = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
				rotationAlpha = Mathf.Clamp(1f - (1f + x) * decay, 0f, 1f);
			}
			Transform3D result = new(currentFrame.Value.Basis.Slerp(targetFrame.Value.Basis, rotationAlpha), position);
			return [
				new RobloxCFrame { Value = result },
				new RobloxCFrame { Value = new Transform3D(Basis.Identity, nextVelocity) }
			];
		}
		throw new NotSupportedException("SmoothDamp supports matching number, Vector2, Vector3, and CFrame values");
	}

	private static (float Value, float Velocity) SmoothDampScalar(float current, float target, float velocity, float smoothTime, float maxSpeed, float dt)
	{
		if (dt <= 0) return (current, velocity);
		float omega = 2f / smoothTime;
		float x = omega * dt;
		float decay = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
		float change = current - target;
		float originalTarget = target;
		float maxChange = maxSpeed * smoothTime;
		change = Mathf.Clamp(change, -maxChange, maxChange);
		target = current - change;
		float temp = (velocity + omega * change) * dt;
		float nextVelocity = (velocity - omega * temp) * decay;
		float output = target + (change + temp) * decay;
		if ((originalTarget - current > 0) == (output > originalTarget)) { output = originalTarget; nextVelocity = (output - originalTarget) / dt; }
		return (output, nextVelocity);
	}

	private static (double Value, double Velocity) SmoothDampDouble(double current, double target, double velocity, float smoothTime, float maxSpeed, float dt)
	{
		if (dt <= 0) return (current, velocity);
		double omega = 2d / smoothTime, x = omega * dt;
		double decay = 1d / (1d + x + 0.48d * x * x + 0.235d * x * x * x);
		double change = current - target, originalTarget = target;
		double maxChange = maxSpeed * (double)smoothTime;
		if (Math.Abs(change) > maxChange) change = Math.CopySign(maxChange, change);
		target = current - change;
		double temp = (velocity + omega * change) * dt;
		double nextVelocity = (velocity - omega * temp) * decay;
		double output = target + (change + temp) * decay;
		if ((originalTarget - current > 0) == (output > originalTarget)) return (originalTarget, 0d);
		return (output, nextVelocity);
	}

	private static (Vector2 Value, Vector2 Velocity) SmoothDampVector(Vector2 current, Vector2 target, Vector2 velocity, float smoothTime, float maxSpeed, float dt)
	{
		if (dt <= 0) return (current, velocity);
		float omega = 2f / smoothTime, x = omega * dt;
		float decay = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
		Vector2 change = current - target;
		Vector2 originalTarget = target;
		float maxChange = maxSpeed * smoothTime;
		if (change.Length() > maxChange && float.IsFinite(maxChange)) change = change.Normalized() * maxChange;
		target = current - change;
		Vector2 temp = (velocity + omega * change) * dt;
		Vector2 nextVelocity = (velocity - omega * temp) * decay;
		Vector2 output = target + (change + temp) * decay;
		if ((originalTarget - current).Dot(output - originalTarget) > 0) { output = originalTarget; nextVelocity = Vector2.Zero; }
		return (output, nextVelocity);
	}

	private static (Vector3 Value, Vector3 Velocity) SmoothDampVector(Vector3 current, Vector3 target, Vector3 velocity, float smoothTime, float maxSpeed, float dt)
	{
		if (dt <= 0) return (current, velocity);
		float omega = 2f / smoothTime, x = omega * dt;
		float decay = 1f / (1f + x + 0.48f * x * x + 0.235f * x * x * x);
		Vector3 change = current - target;
		Vector3 originalTarget = target;
		float maxChange = maxSpeed * smoothTime;
		if (change.Length() > maxChange && float.IsFinite(maxChange)) change = change.Normalized() * maxChange;
		target = current - change;
		Vector3 temp = (velocity + omega * change) * dt;
		Vector3 nextVelocity = (velocity - omega * temp) * decay;
		Vector3 output = target + (change + temp) * decay;
		if ((originalTarget - current).Dot(output - originalTarget) > 0) { output = originalTarget; nextVelocity = Vector3.Zero; }
		return (output, nextVelocity);
	}

	internal static float Evaluate(float alpha, TweenTransitionEnum transition, TweenDirectionEnum direction)
	{
		if (!float.IsFinite(alpha)) throw new ArgumentOutOfRangeException(nameof(alpha), "Tween alpha must be finite");
		alpha = Mathf.Clamp(alpha, 0f, 1f);
		if (alpha <= 0f) return 0f;
		if (alpha >= 1f) return 1f;
		// TweenService is also evaluated by the headless runtime and tests, where
		// Godot's generated Tween bindings are not initialized. Keep the Roblox
		// easing curves managed and deterministic rather than calling into native
		// Godot from this hot path.
		float EaseIn(float t) => transition switch
		{
			TweenTransitionEnum.Linear => t,
			TweenTransitionEnum.Sine => 1f - MathF.Cos(t * MathF.PI / 2f),
			TweenTransitionEnum.Quad => t * t,
			TweenTransitionEnum.Cubic => t * t * t,
			TweenTransitionEnum.Quart => t * t * t * t,
			TweenTransitionEnum.Quint => t * t * t * t * t,
			TweenTransitionEnum.Expo => (float)Math.Pow(2, 10 * (t - 1)),
			TweenTransitionEnum.Circ => 1f - MathF.Sqrt(MathF.Max(0f, 1f - t * t)),
			TweenTransitionEnum.Bounce => 1f - BounceOut(1f - t),
			TweenTransitionEnum.Back => BackIn(t),
			TweenTransitionEnum.Elastic => ElasticIn(t),
			_ => throw new NotSupportedException($"Tween transition {transition} is not supported"),
		};

		float EaseOut(float t) => 1f - EaseIn(1f - t);
		float EaseInOut(float t) => t < .5f
			? EaseIn(t * 2f) / 2f
			: 1f - EaseIn((1f - t) * 2f) / 2f;
		return direction switch
		{
			TweenDirectionEnum.In => EaseIn(alpha),
			TweenDirectionEnum.Out => EaseOut(alpha),
			TweenDirectionEnum.InOut => EaseInOut(alpha),
			TweenDirectionEnum.OutIn => alpha < .5f
				? EaseOut(alpha * 2f) / 2f
				: .5f + EaseIn((alpha - .5f) * 2f) / 2f,
			_ => throw new NotSupportedException($"Tween direction {direction} is not supported"),
		};
	}

	private static float BackIn(float alpha)
	{
		const float overshoot = 1.70158f;
		return alpha * alpha * ((overshoot + 1f) * alpha - overshoot);
	}

	private static float BounceOut(float alpha)
	{
		const float n1 = 7.5625f;
		const float d1 = 2.75f;
		if (alpha < 1f / d1) return n1 * alpha * alpha;
		if (alpha < 2f / d1) { alpha -= 1.5f / d1; return n1 * alpha * alpha + .75f; }
		if (alpha < 2.5f / d1) { alpha -= 2.25f / d1; return n1 * alpha * alpha + .9375f; }
		alpha -= 2.625f / d1;
		return n1 * alpha * alpha + .984375f;
	}

	private static float ElasticIn(float alpha) =>
		(float)(Math.Pow(2, 10 * (alpha - 1)) * Math.Cos((alpha - 1) * 13 * Math.PI / 2));

	internal bool StartRobloxTween(TweenObject tween, RobloxTweenTrack[] tracks)
	{
		if (tracks.Any(track => track.Instance.IsDeleted))
			throw new InvalidOperationException("Cannot play a tween whose target has been deleted");
		try
		{
			foreach (RobloxTweenTrack track in tracks)
			{
				var key = (track.Instance, track.Property);
				if (_propertyOwners.TryGetValue(key, out TweenObject? previous) && !ReferenceEquals(previous, tween)) previous.CancelRoblox();
				if (_propertyOwners.TryGetValue(key, out var newer) && !ReferenceEquals(newer, tween))
				{
					ReleaseRobloxTween(tween, tracks);
					return false;
				}
				_propertyOwners[key] = tween;
				track.CaptureStart();
			}
			// A cancellation callback for a later track may have claimed an
			// earlier one. Never start a tween that only owns part of its goals.
			if (tracks.Any(track => !_propertyOwners.TryGetValue((track.Instance, track.Property), out var owner)
				|| !ReferenceEquals(owner, tween)))
			{
				ReleaseRobloxTween(tween, tracks);
				return false;
			}
		}
		catch
		{
			ReleaseRobloxTween(tween, tracks);
			throw;
		}
		if (!_robloxTweens.Contains(tween)) _robloxTweens.Add(tween);
		return true;
	}

	internal void ReleaseRobloxTween(TweenObject tween, RobloxTweenTrack[] tracks)
	{
		foreach (RobloxTweenTrack track in tracks)
		{
			var key = (track.Instance, track.Property);
			if (_propertyOwners.TryGetValue(key, out TweenObject? owner) && ReferenceEquals(owner, tween)) _propertyOwners.Remove(key);
		}
	}

	internal void ApplyRobloxTrack(RobloxTweenTrack track, float alpha) => track.Write(Interpolate(track.Start!, track.Goal, alpha));

	internal void ApplyRobloxTracks(RobloxTweenTrack[] tracks, TweenTransitionEnum transition, TweenDirectionEnum direction, float alpha)
	{
		float eased = Evaluate(alpha, transition, direction);
		foreach (RobloxTweenTrack track in tracks) ApplyRobloxTrack(track, eased);
	}

	private static object Interpolate(object start, object goal, float alpha) => (start, goal) switch
	{
		(float a, float b) => Mathf.Lerp(a, b, alpha), (double a, double b) => a * (1d - alpha) + b * alpha,
		(Color a, Color b) => a.Lerp(b, alpha),
		(PTColor a, PTColor b) => PTColor.FromGDClass(((Color)a.ToGDClass()).Lerp((Color)b.ToGDClass(), alpha)),
		(PTVector2 a, PTVector2 b) => PTVector2.FromGDClass(((Vector2)a.ToGDClass()).Lerp((Vector2)b.ToGDClass(), alpha)),
		(PTVector3 a, PTVector3 b) => PTVector3.FromGDClass(((Vector3)a.ToGDClass()).Lerp((Vector3)b.ToGDClass(), alpha)),
		(Vector3 a, Vector3 b) => a.Lerp(b, alpha),
		(RobloxCFrame a, RobloxCFrame b) => RobloxCFrame.Lerp(a, b, alpha),
		(RobloxScriptUDim a, RobloxScriptUDim b) => RobloxScriptUDim.New(Mathf.Lerp(a.Scale, b.Scale, alpha), (int)Mathf.Round(Mathf.Lerp(a.Offset, b.Offset, alpha))),
		(RobloxScriptUDim2 a, RobloxScriptUDim2 b) => RobloxScriptUDim2.New(Mathf.Lerp(a.X.Scale, b.X.Scale, alpha), (int)Mathf.Round(Mathf.Lerp(a.X.Offset, b.X.Offset, alpha)), Mathf.Lerp(a.Y.Scale, b.Y.Scale, alpha), (int)Mathf.Round(Mathf.Lerp(a.Y.Offset, b.Y.Offset, alpha))),
		_ => goal,
	};

	private static RobloxTweenTrack? CreateTrack(Instance instance, string property, object goal)
	{
		Func<object?> read;
		Action<object?> write;
		if (instance is Dynamic imported && !string.IsNullOrEmpty(imported.RobloxSourceClass)
			&& property == "Position" && goal is PTVector3 robloxPosition)
		{
			if (!robloxPosition.vector.IsFinite()) return null;
			return new(instance, property, () => imported.RobloxPosition,
				value => imported.RobloxPosition = (PTVector3)value!, robloxPosition);
		}
		if (instance is Dynamic dynamic && goal is PTVector3 && property is "Position" or "Rotation" or "Size")
		{
			read = property switch { "Position" => () => dynamic.Position, "Rotation" => () => dynamic.Rotation, _ => () => dynamic.Size };
			write = property switch { "Position" => value => dynamic.Position = (Vector3)value!, "Rotation" => value => dynamic.Rotation = (Vector3)value!, _ => value => dynamic.Size = (Vector3)value! };
			return new(instance, property, read, write, (Vector3)((PTVector3)goal).ToGDClass());
		}
		if (!RobloxPropertyRegistry.CanWriteLive(instance, property) || !RobloxPropertyRegistry.TryRead(instance, property, out object? start)) return null;
		object? normalizedGoal = NormalizeGoal(start, goal);
		if (normalizedGoal == null) return null;
		read = () => RobloxPropertyRegistry.TryRead(instance, property, out object? value) ? value : null;
		write = value => RobloxPropertyRegistry.TryWrite(instance, property, value);
		return new(instance, property, read, write, normalizedGoal);
	}

	private static object? NormalizeGoal(object? start, object goal) => (start, goal) switch
	{
		(float, float number) when float.IsFinite(number) => number,
		(float, double number) when double.IsFinite(number) && number >= -float.MaxValue && number <= float.MaxValue => (float)number,
		(double, float number) when float.IsFinite(number) => (double)number,
		(double, double number) when double.IsFinite(number) => number,
		(Color, Color color) when float.IsFinite(color.R) && float.IsFinite(color.G) && float.IsFinite(color.B) && float.IsFinite(color.A) => goal,
		(PTColor, PTColor color) when IsFiniteColor((Color)color.ToGDClass()) => color,
		(PTVector2, PTVector2 vector) when ((Vector2)vector.ToGDClass()).IsFinite() => vector,
		(PTVector3, PTVector3 vector) when ((Vector3)vector.ToGDClass()).IsFinite() => vector,
		(Vector3, PTVector3 vector) when ((Vector3)vector.ToGDClass()).IsFinite() => (Vector3)vector.ToGDClass(),
		(Vector3, Vector3 vector) when vector.IsFinite() => vector,
		(RobloxCFrame, RobloxCFrame frame) when frame.Value.Origin.IsFinite() && frame.Value.Basis.IsFinite() => frame,
		(RobloxScriptUDim, RobloxScriptUDim udim) when float.IsFinite(udim.Scale) => udim,
		(RobloxScriptUDim2, RobloxScriptUDim2 udim2) when udim2.X != null && udim2.Y != null
			&& float.IsFinite(udim2.X.Scale) && float.IsFinite(udim2.Y.Scale) => udim2,
		_ => null,
	};

	private static bool IsFiniteColor(Color color) =>
		float.IsFinite(color.R) && float.IsFinite(color.G) && float.IsFinite(color.B) && float.IsFinite(color.A);

	internal static TweenDirectionEnum ResolveDirection(RobloxEnumItem direction)
	{
		if (!string.Equals(direction.EnumType, "EasingDirection", StringComparison.Ordinal))
			throw new ArgumentException("TweenInfo easing direction must be an Enum.EasingDirection item", nameof(direction));
		return direction.Name switch
		{
			"In" => TweenDirectionEnum.In, "Out" => TweenDirectionEnum.Out, "InOut" => TweenDirectionEnum.InOut,
			_ => throw new NotSupportedException($"EasingDirection.{direction.Name} is not supported"),
		};
	}

	internal static TweenTransitionEnum ResolveTransition(RobloxEnumItem style)
	{
		if (!string.Equals(style.EnumType, "EasingStyle", StringComparison.Ordinal))
			throw new ArgumentException("TweenInfo easing style must be an Enum.EasingStyle item", nameof(style));
		return style.Name switch
		{
			"Linear" => TweenTransitionEnum.Linear, "Sine" => TweenTransitionEnum.Sine, "Quad" => TweenTransitionEnum.Quad,
			"Cubic" => TweenTransitionEnum.Cubic, "Quart" => TweenTransitionEnum.Quart, "Quint" => TweenTransitionEnum.Quint,
			"Exponential" => TweenTransitionEnum.Expo, "Circular" => TweenTransitionEnum.Circ, "Bounce" => TweenTransitionEnum.Bounce,
			"Back" => TweenTransitionEnum.Back, "Elastic" => TweenTransitionEnum.Elastic,
			_ => throw new NotSupportedException($"EasingStyle.{style.Name} is not supported"),
		};
	}

	private static bool TryAddRobloxGoal(TweenObject tween, Instance instance, string property, object goal, float time)
	{
		if (instance is Dynamic dynamic)
		{
			switch (property)
			{
				case "Position" when goal is PTVector3 position:
					tween.TweenVector3(dynamic.Position, (Vector3)position.ToGDClass(), time, new(args => dynamic.Position = (Vector3)args[0]!)); return true;
				case "Rotation" when goal is PTVector3 rotation:
					tween.TweenVector3(dynamic.Rotation, (Vector3)rotation.ToGDClass(), time, new(args => dynamic.Rotation = (Vector3)args[0]!)); return true;
				case "Size" when goal is PTVector3 size:
					tween.TweenVector3(dynamic.Size, (Vector3)size.ToGDClass(), time, new(args => dynamic.Size = (Vector3)args[0]!)); return true;
			}
		}
		if (!RobloxPropertyRegistry.TryRead(instance, property, out object? start)) return false;
		if (start is float fromNumber && goal is float or double)
		{
			tween.TweenNumber(fromNumber, Convert.ToSingle(goal), time, new(args => RobloxPropertyRegistry.TryWrite(instance, property, args[0]))); return true;
		}
		if (start is double fromDouble && goal is float or double)
		{
			tween.TweenNumber((float)fromDouble, Convert.ToSingle(goal), time, new(args => RobloxPropertyRegistry.TryWrite(instance, property, (double)(float)args[0]!))); return true;
		}
		if (start is Color fromColor && goal is Color toColor)
		{
			tween.TweenColor(fromColor, toColor, time, new(args => RobloxPropertyRegistry.TryWrite(instance, property, args[0]))); return true;
		}
		if (start is PTColor fromPtColor && goal is PTColor toPtColor)
		{
			tween.TweenColor((Color)fromPtColor.ToGDClass(), (Color)toPtColor.ToGDClass(), time, new(args => RobloxPropertyRegistry.TryWrite(instance, property, PTColor.FromGDClass((Color)args[0]!)))); return true;
		}
		if (start is PTVector2 fromVector2 && goal is PTVector2 toVector2)
		{
			tween.TweenVector2((Vector2)fromVector2.ToGDClass(), (Vector2)toVector2.ToGDClass(), time, new(args => RobloxPropertyRegistry.TryWrite(instance, property, PTVector2.FromGDClass((Vector2)args[0]!)))); return true;
		}
		if (start is PTVector3 fromVector3 && goal is PTVector3 toVector3)
		{
			tween.TweenVector3((Vector3)fromVector3.ToGDClass(), (Vector3)toVector3.ToGDClass(), time, new(args => RobloxPropertyRegistry.TryWrite(instance, property, PTVector3.FromGDClass((Vector3)args[0]!)))); return true;
		}
		return false;
	}

	private int RegisterTween(Tween tw, Instance? target = null, string? property = null)
	{
		CleanupTweens();
		(Instance Instance, string Property)? propertyKey = target is not null && property is not null
			? (target, property)
			: null;
		if (propertyKey is { } key && _legacyPropertyOwners.TryGetValue(key, out int previousId))
			CompatCancel(previousId);

		_tweenCount++;
		int myID = _tweenCount;
		_legacyTweenIDs.Add(myID, new(tw));
		if (propertyKey is { } ownedProperty)
		{
			_legacyPropertyOwners[ownedProperty] = myID;
			_legacyTweenProperties[myID] = ownedProperty;
		}

		void f()
		{
			_legacyTweenIDs.Remove(myID);
			ReleaseLegacyProperty(myID);
			tw.Finished -= f;
		}

		tw.Finished += f;

		return myID;
	}

	private void ReleaseLegacyProperty(int id)
	{
		if (!_legacyTweenProperties.Remove(id, out var key)) return;
		if (_legacyPropertyOwners.TryGetValue(key, out int ownerId) && ownerId == id)
			_legacyPropertyOwners.Remove(key);
	}

	private static void InitLeanEase(Tween tw, LeanTweenType tweenType)
	{
		Tween.TransitionType trans = Tween.TransitionType.Linear;
		Tween.EaseType ease = Tween.EaseType.InOut;

		switch (tweenType)
		{
			case LeanTweenType.linear:
				trans = Tween.TransitionType.Linear;
				ease = Tween.EaseType.InOut;
				break;
			case LeanTweenType.easeInQuad:
				trans = Tween.TransitionType.Quad;
				ease = Tween.EaseType.In;
				break;
			case LeanTweenType.easeOutQuad:
				trans = Tween.TransitionType.Quad;
				ease = Tween.EaseType.Out;
				break;
			case LeanTweenType.easeInOutQuad:
				trans = Tween.TransitionType.Quad;
				ease = Tween.EaseType.InOut;
				break;
			case LeanTweenType.easeInCubic:
				trans = Tween.TransitionType.Cubic;
				ease = Tween.EaseType.In;
				break;
			case LeanTweenType.easeOutCubic:
				trans = Tween.TransitionType.Cubic;
				ease = Tween.EaseType.Out;
				break;
			case LeanTweenType.easeInOutCubic:
				trans = Tween.TransitionType.Cubic;
				ease = Tween.EaseType.InOut;
				break;
			case LeanTweenType.easeInQuart:
				trans = Tween.TransitionType.Quart;
				ease = Tween.EaseType.In;
				break;
			case LeanTweenType.easeOutQuart:
				trans = Tween.TransitionType.Quart;
				ease = Tween.EaseType.Out;
				break;
			case LeanTweenType.easeInOutQuart:
				trans = Tween.TransitionType.Quart;
				ease = Tween.EaseType.InOut;
				break;
			case LeanTweenType.easeInQuint:
				trans = Tween.TransitionType.Quint;
				ease = Tween.EaseType.In;
				break;
			case LeanTweenType.easeOutQuint:
				trans = Tween.TransitionType.Quint;
				ease = Tween.EaseType.Out;
				break;
			case LeanTweenType.easeInOutQuint:
				trans = Tween.TransitionType.Quint;
				ease = Tween.EaseType.InOut;
				break;
			case LeanTweenType.easeInSine:
				trans = Tween.TransitionType.Sine;
				ease = Tween.EaseType.In;
				break;
			case LeanTweenType.easeOutSine:
				trans = Tween.TransitionType.Sine;
				ease = Tween.EaseType.Out;
				break;
			case LeanTweenType.easeInOutSine:
				trans = Tween.TransitionType.Sine;
				ease = Tween.EaseType.InOut;
				break;
			case LeanTweenType.easeInExpo:
				trans = Tween.TransitionType.Expo;
				ease = Tween.EaseType.In;
				break;
			case LeanTweenType.easeOutExpo:
				trans = Tween.TransitionType.Expo;
				ease = Tween.EaseType.Out;
				break;
			case LeanTweenType.easeInOutExpo:
				trans = Tween.TransitionType.Expo;
				ease = Tween.EaseType.InOut;
				break;
			case LeanTweenType.easeInCirc:
				trans = Tween.TransitionType.Circ;
				ease = Tween.EaseType.In;
				break;
			case LeanTweenType.easeOutCirc:
				trans = Tween.TransitionType.Circ;
				ease = Tween.EaseType.Out;
				break;
			case LeanTweenType.easeInOutCirc:
				trans = Tween.TransitionType.Circ;
				ease = Tween.EaseType.InOut;
				break;
			case LeanTweenType.easeInBounce:
				trans = Tween.TransitionType.Bounce;
				ease = Tween.EaseType.In;
				break;
			case LeanTweenType.easeOutBounce:
				trans = Tween.TransitionType.Bounce;
				ease = Tween.EaseType.Out;
				break;
			case LeanTweenType.easeInOutBounce:
				trans = Tween.TransitionType.Bounce;
				ease = Tween.EaseType.InOut;
				break;
			case LeanTweenType.easeInBack:
				trans = Tween.TransitionType.Back;
				ease = Tween.EaseType.In;
				break;
			case LeanTweenType.easeOutBack:
				trans = Tween.TransitionType.Back;
				ease = Tween.EaseType.Out;
				break;
			case LeanTweenType.easeInOutBack:
				trans = Tween.TransitionType.Back;
				ease = Tween.EaseType.InOut;
				break;
			case LeanTweenType.easeInElastic:
				trans = Tween.TransitionType.Elastic;
				ease = Tween.EaseType.In;
				break;
			case LeanTweenType.easeOutElastic:
				trans = Tween.TransitionType.Elastic;
				ease = Tween.EaseType.Out;
				break;
			case LeanTweenType.easeInOutElastic:
				trans = Tween.TransitionType.Elastic;
				ease = Tween.EaseType.InOut;
				break;
			case LeanTweenType.easeSpring:
				trans = Tween.TransitionType.Spring;
				ease = Tween.EaseType.Out;
				break;
		}

		tw.SetTrans(trans);
		tw.SetEase(ease);
	}


	[ScriptLegacyMethod("TweenPosition")]
	public int CompatTweenPosition(Dynamic target, Vector3 destination, float time, LeanTweenType tweenType = LeanTweenType.linear, PTCallback? callOnComplete = null)
	{
		return CompatTweenVector3(target.Position, destination, time, new((v3) =>
		{
			target.Position = (Vector3)v3[0]!;
		}), tweenType, callOnComplete, target, nameof(target.Position));
	}

	[ScriptLegacyMethod("TweenRotation")]
	public int CompatTweenRotation(Dynamic target, Vector3 destination, float time, LeanTweenType tweenType = LeanTweenType.linear, PTCallback? callOnComplete = null)
	{
		return CompatTweenVector3(target.Rotation, destination, time, new((rotation) =>
		{
			target.Rotation = (Vector3)rotation[0]!;
		}), tweenType, callOnComplete, target, nameof(target.Rotation));
	}

	[ScriptLegacyMethod("TweenSize")]
	public int CompatTweenSize(Dynamic target, Vector3 destination, float time, LeanTweenType tweenType = LeanTweenType.linear, PTCallback? callOnComplete = null)
	{
		return CompatTweenVector3(target.Size, destination, time, new((v3) =>
		{
			target.Size = (Vector3)v3[0]!;
		}), tweenType, callOnComplete, target, nameof(target.Size));
	}

	[ScriptLegacyMethod("TweenNumber")]
	public int CompatTweenNumber(float from, float to, float time, PTCallback? callback, LeanTweenType tweenType = LeanTweenType.linear, PTCallback? callOnComplete = null)
	{
		Tween tw = GDNode.CreateTween();
		InitLeanEase(tw, tweenType);

		tw.TweenMethod(Callable.From((float val) =>
		{
			callback?.Invoke(val);
		}), from, to, time);

		void callComplete()
		{
			callOnComplete?.Invoke();
			tw.Finished -= callComplete;
		}

		tw.Finished += callComplete;

		return RegisterTween(tw);
	}

	[ScriptLegacyMethod("TweenColor")]
	public int CompatTweenColor(Color from, Color to, float time, PTCallback? callback, LeanTweenType tweenType = LeanTweenType.linear, PTCallback? callOnComplete = null)
	{
		Tween tw = GDNode.CreateTween();
		InitLeanEase(tw, tweenType);

		tw.TweenMethod(Callable.From((Color val) =>
		{
			callback?.Invoke(val);
		}), from, to, time);

		void callComplete()
		{
			callOnComplete?.Invoke();
			tw.Finished -= callComplete;
		}

		tw.Finished += callComplete;

		return RegisterTween(tw);
	}

	[ScriptLegacyMethod("TweenVector3")]
	public int CompatTweenVector3(Vector3 from, Vector3 to, float time, PTCallback? callback, LeanTweenType tweenType = LeanTweenType.linear, PTCallback? callOnComplete = null)
		=> CompatTweenVector3(from, to, time, callback, tweenType, callOnComplete, null, null);

	private int CompatTweenVector3(Vector3 from, Vector3 to, float time, PTCallback? callback,
		LeanTweenType tweenType, PTCallback? callOnComplete, Instance? target, string? property)
	{
		Tween tw = GDNode.CreateTween();
		InitLeanEase(tw, tweenType);

		tw.TweenMethod(Callable.From((Vector3 val) =>
		{
			callback?.Invoke(val);
		}), from, to, time);

		void callComplete()
		{
			callOnComplete?.Invoke();
			tw.Finished -= callComplete;
		}

		tw.Finished += callComplete;

		return RegisterTween(tw, target, property);
	}

	[ScriptLegacyMethod("TweenVector2")]
	public int CompatTweenVector2(Vector2 from, Vector2 to, float time, PTCallback? callback, LeanTweenType tweenType = LeanTweenType.linear, PTCallback? callOnComplete = null)
	{
		Tween tw = GDNode.CreateTween();
		InitLeanEase(tw, tweenType);

		tw.TweenMethod(Callable.From((Vector2 val) =>
		{
			callback?.Invoke(val);
		}), from, to, time);

		void callComplete()
		{
			callOnComplete?.Invoke();
			tw.Finished -= callComplete;
		}

		tw.Finished += callComplete;

		return RegisterTween(tw);
	}

	[ScriptLegacyMethod("Cancel")]
	public void CompatCancel(int id, bool _ = false)
	{
		ReleaseLegacyProperty(id);
		if (_legacyTweenIDs.TryGetValue(id, out WeakReference<Tween>? wtw) && wtw.TryGetTarget(out var tw))
		{
			tw.Stop();
		}
		_legacyTweenIDs.Remove(id);
	}

	[ScriptLegacyMethod("CancelAll")]
	public void CompatCancelAll()
	{
		foreach (int id in _legacyTweenIDs.Keys.ToArray())
		{
			CompatCancel(id);
		}
	}

	public class TweenObject : IScriptObject
	{
		internal Tween tween = null!;
		internal RobloxTweenState? RobloxState { get; private set; }
		private bool _looped = false;
		private bool _parallel = true;
		private float _speedScale = 1;
		private TweenDirectionEnum _direction;
		private TweenTransitionEnum _transition;

		[ScriptProperty]
		public bool Looped
		{
			get => _looped;
			set
			{
				_looped = value;
				tween.SetLoops(_looped ? 0 : 1);
			}
		}

		[ScriptProperty]
		public bool Parallel
		{
			get => _parallel;
			set
			{
				_parallel = value;
				tween.SetParallel(_parallel);
			}
		}


		[ScriptProperty]
		public float SpeedScale
		{
			get => _speedScale;
			set
			{
				_speedScale = value;
				tween.SetSpeedScale(_speedScale);
			}
		}

		[ScriptProperty]
		public TweenDirectionEnum Direction
		{
			get => _direction;
			set
			{
				_direction = value;
				tween.SetEase(value switch
				{
					TweenDirectionEnum.In => Tween.EaseType.In,
					TweenDirectionEnum.Out => Tween.EaseType.Out,
					TweenDirectionEnum.InOut => Tween.EaseType.InOut,
					TweenDirectionEnum.OutIn => Tween.EaseType.OutIn,
					_ => throw new ArgumentOutOfRangeException(nameof(value), "Tween direction is out of range"),
				});
			}
		}

		[ScriptProperty]
		public TweenTransitionEnum Transition
		{
			get => _transition;
			set
			{
				_transition = value;
				tween.SetTrans(value switch
				{
					TweenTransitionEnum.Linear => Tween.TransitionType.Linear,
					TweenTransitionEnum.Sine => Tween.TransitionType.Sine,
					TweenTransitionEnum.Quint => Tween.TransitionType.Quint,
					TweenTransitionEnum.Quart => Tween.TransitionType.Quart,
					TweenTransitionEnum.Quad => Tween.TransitionType.Quad,
					TweenTransitionEnum.Expo => Tween.TransitionType.Expo,
					TweenTransitionEnum.Elastic => Tween.TransitionType.Elastic,
					TweenTransitionEnum.Cubic => Tween.TransitionType.Cubic,
					TweenTransitionEnum.Circ => Tween.TransitionType.Circ,
					TweenTransitionEnum.Bounce => Tween.TransitionType.Bounce,
					TweenTransitionEnum.Back => Tween.TransitionType.Back,
					TweenTransitionEnum.Spring => Tween.TransitionType.Spring,
					_ => throw new ArgumentOutOfRangeException(nameof(value), "Tween transition is out of range"),
				});
			}
		}

		[ScriptProperty] public bool IsRunning => RobloxState?.IsRunning ?? tween.IsRunning();
		[ScriptProperty] public double ElapsedTime => RobloxState?.Elapsed ?? tween.GetTotalElapsedTime();
		[ScriptProperty] public PTSignal Finished { get; private set; } = new();
		[ScriptProperty] public PTSignal Canceled { get; private set; } = new();
		[ScriptProperty] public Instance? Instance => RobloxState?.Target;
		[ScriptProperty] public RobloxTweenInfo? TweenInfo => RobloxState?.Info;
		[ScriptProperty] public RobloxEnumItem PlaybackState => RobloxState?.PlaybackState ?? new("PlaybackState", "Begin", 0);
		[ScriptProperty] public PTSignal<RobloxEnumItem> Completed { get; private set; } = new();

		public void Init()
		{
			Looped = false;
			Parallel = true;
			tween.Finished += () => { Finished.Invoke(); };
		}

		internal void ConfigureRoblox(TweenService service, Instance target, RobloxTweenInfo info,
			TweenTransitionEnum transition, TweenDirectionEnum direction, RobloxTweenTrack[] tracks)
		{
			_direction = direction;
			_transition = transition;
			RobloxState = new RobloxTweenState(this, service, target, info, transition, direction, tracks);
		}

		internal void AdvanceRoblox(double delta) => RobloxState?.Advance(delta);
		internal void CancelRoblox() => RobloxState?.Cancel();

		[ScriptMethod]
		public TweenObject SetDirection(TweenDirectionEnum dir)
		{
			Direction = dir;
			return this;
		}

		[ScriptMethod]
		public TweenObject SetTrans(TweenTransitionEnum trans)
		{
			Transition = trans;
			return this;
		}

		[ScriptMethod]
		public TweenObject TweenPosition(Dynamic target, Vector3 destination, float time)
		{
			return TweenVector3(target.Position, destination, time, new((v3) =>
			{
				target.Position = (Vector3)v3[0]!;
			}));
		}

		[ScriptMethod]
		public TweenObject TweenRotation(Dynamic target, Vector3 destination, float time)
		{
			return TweenQuaternion(target.Quaternion, Quaternion.FromEuler(destination.DegToRad()), time, new((q) =>
			{
				target.Quaternion = (Quaternion)q[0]!;
			}));
		}

		[ScriptMethod]
		public TweenObject TweenSize(Dynamic target, Vector3 destination, float time)
		{
			return TweenVector3(target.Size, destination, time, new((v3) =>
			{
				target.Size = (Vector3)v3[0]!;
			}));
		}

		[ScriptMethod]
		public TweenObject TweenColor(Color from, Color to, float time, PTCallback callback)
		{
			tween.TweenMethod(Callable.From((Color val) =>
			{
				callback.Invoke(val);
			}), from, to, time);
			return this;
		}

		[ScriptMethod]
		public TweenObject TweenNumber(float from, float to, float time, PTCallback callback)
		{
			tween.TweenMethod(Callable.From((float val) =>
			{
				callback.Invoke(val);
			}), from, to, time);
			return this;
		}

		[ScriptMethod]
		public TweenObject TweenVector2(Vector2 from, Vector2 to, float time, PTCallback callback)
		{
			tween.TweenMethod(Callable.From((Vector2 val) =>
			{
				callback.Invoke(val);
			}), from, to, time);
			return this;
		}

		[ScriptMethod]
		public TweenObject TweenVector3(Vector3 from, Vector3 to, float time, PTCallback callback)
		{
			tween.TweenMethod(Callable.From((Vector3 val) =>
			{
				callback.Invoke(val);
			}), from, to, time);
			return this;
		}

		[ScriptMethod]
		public TweenObject TweenQuaternion(Quaternion from, Quaternion to, float time, PTCallback callback)
		{
			tween.TweenMethod(Callable.From((Quaternion val) =>
			{
				callback.Invoke(val);
			}), from, to, time);
			return this;
		}

		[ScriptMethod]
		public void Play()
		{
			if (RobloxState != null) { RobloxState.Play(); return; }
			tween.Play();
		}


		[ScriptMethod]
		public void Pause()
		{
			if (RobloxState != null) { RobloxState.Pause(); return; }
			tween.Pause();
		}

		[ScriptMethod]
		public void Stop()
		{
			if (RobloxState != null) { RobloxState.Cancel(); return; }
			tween.Stop();
		}

		[ScriptMethod]
		public TweenObject Interval(float sec)
		{
			tween.TweenInterval(sec);
			return this;
		}

		[ScriptMethod]
		public TweenObject Chain()
		{
			tween.Chain();
			return this;
		}

		[ScriptMethod]
		public void Cancel(bool callFinished = false)
		{
			if (RobloxState != null) { RobloxState.Cancel(); return; }
			tween.Kill();
			Canceled.Invoke();
			if (callFinished)
			{
				Finished.Invoke();
			}
		}
	}

	internal sealed class RobloxTweenState
	{
		private readonly TweenObject _owner;
		private readonly TweenService _service;
		private readonly TweenTransitionEnum _transition;
		private readonly TweenDirectionEnum _direction;
		private readonly RobloxTweenTrack[] _tracks;
		private double _cycleElapsed;
		private double _delayRemaining;
		private long _completedCycles;
		private bool _starting;
		private RobloxEnumItem _playbackState = State("Begin");

		public RobloxTweenState(TweenObject owner, TweenService service, Instance target, RobloxTweenInfo info,
			TweenTransitionEnum transition, TweenDirectionEnum direction, RobloxTweenTrack[] tracks)
		{
			_owner = owner; _service = service; Target = target; Info = info;
			_transition = transition; _direction = direction; _tracks = tracks;
		}

		public Instance Target { get; }
		public RobloxTweenInfo Info { get; }
		public RobloxEnumItem PlaybackState => _playbackState;
		public double Elapsed => _cycleElapsed;
		public bool IsRunning => Name is "Delayed" or "Playing";
		public bool IsTerminal => Name is "Completed" or "Cancelled";
		private string Name => _playbackState.Name;

		public void Play()
		{
			// A yielding weapon coroutine may resume after round cleanup. Use
			// the same terminal state as deletion during Advance, without touching
			// freed property targets or acquiring property ownership.
			if (Target.IsDeleted)
			{
				_service.ReleaseRobloxTween(_owner, _tracks);
				_cycleElapsed = 0; _delayRemaining = 0;
				if (Name != "Cancelled") SetState("Cancelled", fireCompleted: true);
				return;
			}
			if (_starting || Name is "Playing" or "Delayed") return;
			if (Name == "Paused") { SetState(_delayRemaining > 0 ? "Delayed" : "Playing"); return; }
			bool started;
			_starting = true;
			try { started = _service.StartRobloxTween(_owner, _tracks); }
			finally { _starting = false; }
			_cycleElapsed = 0; _completedCycles = 0; _delayRemaining = Info.DelayTime;
			if (!started)
			{
				SetState("Cancelled", fireCompleted: true);
				return;
			}
			SetState(_delayRemaining > 0 ? "Delayed" : "Playing");
			if (_delayRemaining <= 0 && Info.Time <= 0) Advance(0);
		}

		public void Pause()
		{
			if (!IsRunning) return;
			SetState("Paused");
		}

		public void Cancel()
		{
			if (Name is "Begin" or "Completed" or "Cancelled") return;
			_service.ReleaseRobloxTween(_owner, _tracks);
			_cycleElapsed = 0; _delayRemaining = 0;
			SetState("Cancelled", fireCompleted: true);
		}

		public void Advance(double delta)
		{
			if (Target.IsDeleted)
			{
				if (Name is not "Begin" and not "Completed" and not "Cancelled") Cancel();
				return;
			}
			if (!IsRunning || delta < 0) return;
			delta = double.IsFinite(delta) ? delta : 0;
			if (Name == "Delayed")
			{
				double consumed = Math.Min(delta, _delayRemaining);
				_delayRemaining -= consumed; delta -= consumed;
				if (_delayRemaining <= 0) SetState("Playing");
				if (Name != "Playing") return;
			}
			if (Info.Time <= 0)
			{
				_service.ApplyRobloxTracks(_tracks, _transition, _direction, Info.Reverses ? 0 : 1);
				CompleteCycle();
				return;
			}
			// A large frame delta (or a tiny duration with RepeatCount = -1) used to
			// execute up to 4,096 property writes here, then silently discard time.
			// Tween tracks have no per-cycle callbacks, so collapse elapsed time to
			// the one phase that is actually visible this frame.
			double cycleTime = Info.Time * (Info.Reverses ? 2.0 : 1.0);
			double delayTime = Info.DelayTime;
			long totalCycles = Info.RepeatCount < 0 ? long.MaxValue : (long)Info.RepeatCount + 1;
			long remainingCycles = totalCycles - _completedCycles;
			double timeToFinish = (cycleTime - _cycleElapsed) + Math.Max(0, remainingCycles - 1) * (cycleTime + delayTime);
			if (Info.RepeatCount >= 0 && delta >= timeToFinish)
			{
				_completedCycles = totalCycles;
				_service.ApplyRobloxTracks(_tracks, _transition, _direction,
					Info.Reverses ? 0 : 1);
				_service.ReleaseRobloxTween(_owner, _tracks);
				SetState("Completed", fireCompleted: true);
				return;
			}

			double position = _cycleElapsed + delta;
			double period = cycleTime + delayTime;
			double completedValue = Math.Floor((position + delayTime) / period);
			long completedNow = completedValue >= long.MaxValue ? long.MaxValue : (long)completedValue;
			_completedCycles = completedNow > long.MaxValue - _completedCycles
				? long.MaxValue : _completedCycles + completedNow;
			double phase = (position + delayTime) % period;
			float alpha;
			if (phase < delayTime)
			{
				_cycleElapsed = 0;
				_delayRemaining = delayTime - phase;
				SetState("Delayed");
				alpha = 0;
			}
			else
			{
				_cycleElapsed = phase - delayTime;
				_delayRemaining = 0;
				SetState("Playing");
				double legProgress = _cycleElapsed / Info.Time;
				alpha = (float)Math.Clamp(Info.Reverses && legProgress > 1 ? 2 - legProgress : legProgress, 0, 1);
			}
			_service.ApplyRobloxTracks(_tracks, _transition, _direction, alpha);
		}

		private void CompleteCycle()
		{
			_completedCycles++;
			bool done = Info.RepeatCount >= 0 && _completedCycles >= (long)Info.RepeatCount + 1;
			if (done)
			{
				_service.ApplyRobloxTracks(_tracks, _transition, _direction, Info.Reverses ? 0 : 1);
				_service.ReleaseRobloxTween(_owner, _tracks);
				SetState("Completed", fireCompleted: true);
				return;
			}
			_cycleElapsed = 0;
			if (!Info.Reverses) _service.ApplyRobloxTracks(_tracks, _transition, _direction, 0);
			_delayRemaining = Info.DelayTime;
			if (_delayRemaining > 0) SetState("Delayed");
		}

		private void SetState(string name, bool fireCompleted = false)
		{
			_playbackState = State(name);
			if (fireCompleted) _owner.Completed.Invoke(_playbackState);
		}

		private static RobloxEnumItem State(string name) => new("PlaybackState", name, name switch
		{
			"Begin" => 0, "Delayed" => 1, "Playing" => 2, "Paused" => 3, "Completed" => 4, "Cancelled" => 5, _ => 0,
		});
	}

	[ScriptEnum]
	public enum TweenTransitionEnum
	{
		Linear,
		Sine,
		Quint,
		Quart,
		Quad,
		Expo,
		Elastic,
		Cubic,
		Circ,
		Bounce,
		Back,
		Spring
	}

	[ScriptEnum]
	public enum TweenDirectionEnum
	{
		In,
		Out,
		InOut,
		OutIn
	}
}

internal sealed class RobloxTweenTrack(Instance instance, string property, Func<object?> read, Action<object?> write, object goal)
{
	public Instance Instance { get; } = instance;
	public string Property { get; } = property;
	public Func<object?> Read { get; } = read;
	public Action<object?> Write { get; } = write;
	public object Goal { get; } = goal;
	public object? Start { get; private set; }

	public void CaptureStart() => Start = Read() ?? throw new InvalidOperationException($"Tween target {Instance.ClassName}.{Property} became unavailable before playback");
}

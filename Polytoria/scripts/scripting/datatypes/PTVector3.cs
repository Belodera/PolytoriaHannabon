// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Compatibility.Roblox;
using Polytoria.Utils;
using System;

namespace Polytoria.Scripting.Datatypes;

public class PTVector3 : IScriptGDObject
{
	internal Vector3 vector;

	[ScriptProperty] public float X { get => vector.X; set => vector.X = value; }
	[ScriptProperty] public float Y { get => vector.Y; set => vector.Y = value; }
	[ScriptProperty] public float Z { get => vector.Z; set => vector.Z = value; }

	[ScriptProperty] public static PTVector3 Forward => New(0, 0, -1);
	[ScriptProperty] public static PTVector3 Back => New(0, 0, 1);
	[ScriptProperty] public static PTVector3 Down => New(0, -1, 0);
	[ScriptProperty] public static PTVector3 Left => New(-1, 0, 0);
	[ScriptProperty] public static PTVector3 One => New(1, 1, 1);
	[ScriptProperty] public static PTVector3 Zero => New(0, 0, 0);
	[ScriptProperty] public static PTVector3 Right => New(1, 0, 0);
	[ScriptProperty] public static PTVector3 Up => New(0, 1, 0);
	[ScriptLegacyProperty("xAxis")] public static PTVector3 XAxis => New(1, 0, 0);
	[ScriptLegacyProperty("yAxis")] public static PTVector3 YAxis => New(0, 1, 0);
	[ScriptLegacyProperty("zAxis")] public static PTVector3 ZAxis => New(0, 0, 1);

	[ScriptLegacyMethod("FromAxis", ConvertParamsToGD = false)]
	public static PTVector3 RobloxFromAxis(RobloxEnumItem axis) => axis is { EnumType: "Axis" } ? axis.Value switch
	{
		0 => XAxis, 1 => YAxis, 2 => ZAxis,
		_ => throw new ArgumentException("Expected Enum.Axis.", nameof(axis)),
	} : throw new ArgumentException("Expected Enum.Axis.", nameof(axis));

	[ScriptLegacyMethod("FromNormalId", ConvertParamsToGD = false)]
	public static PTVector3 RobloxFromNormalId(RobloxEnumItem normal) => normal is { EnumType: "NormalId" } ? normal.Value switch
	{
		0 => Right, 1 => Up, 2 => Back, 3 => Left, 4 => Down, 5 => Forward,
		_ => throw new ArgumentException("Expected Enum.NormalId.", nameof(normal)),
	} : throw new ArgumentException("Expected Enum.NormalId.", nameof(normal));

	private double Length => System.Math.Sqrt((double)X * X + (double)Y * Y + (double)Z * Z);
	[ScriptProperty] public float Magnitude => (float)Length;
	[ScriptProperty, ScriptLegacyProperty("Unit")] public PTVector3 Normalized => Normalize(this);
	[ScriptProperty] public float SqrMagnitude => vector.LengthSquared();

	public static PTVector3 FromGDClass(Vector3 vec)
	{
		return new PTVector3()
		{
			vector = vec
		};
	}

	public object ToGDClass()
	{
		return vector;
	}

	[ScriptMethod]
	public static PTVector3 New()
	{
		return new()
		{
			X = 0,
			Y = 0,
			Z = 0
		};
	}

	[ScriptMethod]
	public static PTVector3 New(float d)
	{
		return new()
		{
			X = d,
			Y = d,
			Z = d
		};
	}

	[ScriptMethod]
	public static PTVector3 New(float x, float y)
	{
		return new()
		{
			X = x,
			Y = y,
			Z = 0
		};
	}

	[ScriptMethod]
	public static PTVector3 New(float x, float y, float z)
	{
		//PT.Print("New vector3: ", x, y, z);
		return new()
		{
			X = x,
			Y = y,
			Z = z
		};
	}

	// Luau numbers are doubles. Infinite vector components are legitimate for
	// BodyMover force limits; world transforms validate finiteness separately.
	[ScriptMethod]
	public static PTVector3 New(double x, double y, double z) => FromGDClass(new Vector3((float)x, (float)y, (float)z));

	[ScriptMethod]
	public static PTVector3 New(PTVector2 v)
	{
		return new()
		{
			X = v.X,
			Y = v.Y,
			Z = 0
		};
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Add)]
	public static PTVector3 Add(PTVector3 a, PTVector3 b)
	{
		return FromGDClass(a.vector + b.vector);
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Sub)]
	public static PTVector3 SubVectorVector(PTVector3 a, PTVector3 b)
	=> FromGDClass(a.vector - b.vector);

	[ScriptMetamethod(ScriptObjectMetamethod.Sub)]
	public static PTVector3 SubVectorQuaternion(PTVector3 a, PTQuaternion q)
		=> FromGDClass(a.vector - new Vector3(q.X, q.Y, q.Z));

	[ScriptMetamethod(ScriptObjectMetamethod.Mul)]
	public static PTVector3 MulVectorVector(PTVector3 a, PTVector3 b)
	=> FromGDClass(a.vector * b.vector);

	[ScriptMetamethod(ScriptObjectMetamethod.Mul)]
	public static PTVector3 MulVectorScalar(PTVector3 a, double scalar)
		=> FromGDClass(a.vector * (float)scalar);

	[ScriptMetamethod(ScriptObjectMetamethod.Mul)]
	public static PTVector3 MulScalarVector(double scalar, PTVector3 b)
		=> FromGDClass(b.vector * (float)scalar);

	[ScriptMetamethod(ScriptObjectMetamethod.Mul)]
	public static PTVector3 MulVectorQuaternion(PTVector3 a, PTQuaternion q)
		=> FromGDClass(a.vector * q.quat.Normalized());

	[ScriptMetamethod(ScriptObjectMetamethod.Div)]
	public static PTVector3 Div(PTVector3 a, PTVector3 b) => FromGDClass(new Vector3(a.X / b.X, a.Y / b.Y, a.Z / b.Z));

	[ScriptMetamethod(ScriptObjectMetamethod.Div)]
	public static PTVector3 Div(PTVector3 a, double b)
	{
		return FromGDClass(a.vector / (float)b);
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Mod)]
	public static PTVector3 Mod(PTVector3 a, PTVector3 b)
	{
		return FromGDClass(new Vector3(
			a.vector.X % b.vector.X,
			a.vector.Y % b.vector.Y,
			a.vector.Z % b.vector.Z
		));
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Unm)]
	public static PTVector3 Unm(PTVector3 a)
	{
		return FromGDClass(-a.vector);
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Pow)]
	public static PTVector3 Pow(PTVector3 a, PTVector3 b)
	{
		return FromGDClass(new Vector3(
			(float)Math.Pow(a.vector.X, b.vector.X),
			(float)Math.Pow(a.vector.Y, b.vector.Y),
			(float)Math.Pow(a.vector.Z, b.vector.Z)
		));
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Eq)]
	public static bool Eq(PTVector3 a, PTVector3 b)
	{
		return a.vector == b.vector;
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Lt)]
	public static bool Lt(PTVector3 a, PTVector3 b)
	{
		return a.vector.LengthSquared() < b.vector.LengthSquared();
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Le)]
	public static bool Le(PTVector3 a, PTVector3 b)
	{
		return a.vector.LengthSquared() <= b.vector.LengthSquared();
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Len)]
	public static double Len(PTVector3 a)
	{
		return a.Length;
	}

	[ScriptMetamethod(ScriptObjectMetamethod.ToString)]
	public static string ToString(PTVector3? v)
	{
		if (v == null) return "<Vector3>";
		return $"<Vector3:({v.vector.X}, {v.vector.Y}, {v.vector.Z})>";
	}

	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static float Angle(PTVector3 from, PTVector3 to) => from.vector.AngleTo(to.vector);
	[ScriptMethod("RobloxAngle", ConvertParamsToGD = false, SemiStatic = true), ScriptLegacyMethod("Angle", ConvertParamsToGD = false)]
	public static float RobloxAngle(PTVector3 from, PTVector3 to, PTVector3? axis = null) =>
		axis == null ? Angle(from, to) : SignedAngle(from, to, axis);
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)]
	public static PTVector3 ClampMagnitude(PTVector3 value, float maxLength)
	{
		double x = value.X, y = value.Y, z = value.Z;
		double length = Math.Sqrt(x * x + y * y + z * z);
		double limit = Math.Max(0, maxLength);
		return length > limit
			? FromGDClass(new Vector3((float)(x * limit / length), (float)(y * limit / length), (float)(z * limit / length)))
			: FromGDClass(value.vector);
	}
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 Cross(PTVector3 lhs, PTVector3 rhs) => FromGDClass(lhs.vector.Cross(rhs.vector));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static float Distance(PTVector3 a, PTVector3 b) => a.vector.DistanceTo(b.vector);
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static float SqrDistance(PTVector3 a, PTVector3 b) => a.vector.DistanceSquaredTo(b.vector);
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static float Dot(PTVector3 lhs, PTVector3 rhs) => lhs.vector.Dot(rhs.vector);
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)]
	public static PTVector3 Lerp(PTVector3 a, PTVector3 b, float t)
	{
		static float Component(float from, float to, float alpha) => (float)(from + ((double)to - from) * alpha);
		return New(Component(a.X, b.X, t), Component(a.Y, b.Y, t), Component(a.Z, b.Z, t));
	}
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 Max(PTVector3 lhs, PTVector3 rhs) => FromGDClass(lhs.vector.Max(rhs.vector));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 Min(PTVector3 lhs, PTVector3 rhs) => FromGDClass(lhs.vector.Min(rhs.vector));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 MoveTowards(PTVector3 current, PTVector3 target, float maxDistanceDelta) => FromGDClass(current.vector.MoveToward(target.vector, maxDistanceDelta));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)]
	public static PTVector3 Normalize(PTVector3 value)
	{
		double length = value.Length;
		return length == 0 ? Zero : New((float)(value.X / length), (float)(value.Y / length), (float)(value.Z / length));
	}
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)]
	public static PTVector3 Project(PTVector3 vector, PTVector3 onNormal)
	{
		double x = onNormal.X, y = onNormal.Y, z = onNormal.Z;
		double squared = x * x + y * y + z * z;
		if (squared == 0) return Zero;
		double scale = (vector.X * x + vector.Y * y + vector.Z * z) / squared;
		return FromGDClass(new Vector3((float)(x * scale), (float)(y * scale), (float)(z * scale)));
	}
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 ProjectOnPlane(PTVector3 vector, PTVector3 planeNormal) => FromGDClass(vector.vector.Slide(planeNormal.vector.Normalized()));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 Reflect(PTVector3 inDirection, PTVector3 inNormal) => FromGDClass(inDirection.vector.Bounce(inNormal.vector));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)]
	public static PTVector3 RotateTowards(PTVector3 current, PTVector3 target, float maxRadiansDelta, float maxMagnitudeDelta)
	{
		float currentMagnitude = current.vector.Length();
		float targetMagnitude = target.vector.Length();
		float magnitude = Mathf.MoveToward(currentMagnitude, targetMagnitude, maxMagnitudeDelta);
		if (currentMagnitude <= Mathf.Epsilon)
			return FromGDClass(target.vector.Normalized() * magnitude);
		if (targetMagnitude <= Mathf.Epsilon)
			return FromGDClass(current.vector.Normalized() * magnitude);

		Vector3 from = current.vector / currentMagnitude;
		Vector3 to = target.vector / targetMagnitude;
		float angle = Mathf.Acos(Mathf.Clamp(from.Dot(to), -1f, 1f));
		float step = Mathf.Clamp(maxRadiansDelta, angle - Mathf.Pi, angle);
		Vector3 direction;
		if (maxRadiansDelta >= 0 && angle <= maxRadiansDelta)
		{
			direction = to;
		}
		else
		{
			Vector3 axis = from.Cross(to);
			if (axis.LengthSquared() <= Mathf.Epsilon)
			{
				if (step == 0)
					direction = from;
				else
				{
					axis = from.Cross(Mathf.Abs(from.X) < 0.9f ? Vector3.Right : Vector3.Up).Normalized();
					direction = from.Rotated(axis, step);
				}
			}
			else
			{
				direction = from.Rotated(axis.Normalized(), step);
			}
		}
		return FromGDClass(direction * magnitude);
	}
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)]
	public static PTVector3 Scale(PTVector3 a, PTVector3 b) => FromGDClass(a.vector * b.vector);
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static float SignedAngle(PTVector3 from, PTVector3 to, PTVector3 axis) => from.vector.SignedAngleTo(to.vector, axis.vector);

	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)]
	public static PTVector3 Slerp(PTVector3 a, PTVector3 b, float t)
	{
		float magnitudeA = a.vector.Length();
		float magnitudeB = b.vector.Length();
		if (magnitudeA <= Mathf.Epsilon || magnitudeB <= Mathf.Epsilon)
			return FromGDClass(a.vector.Lerp(b.vector, t));

		Vector3 start = a.vector / magnitudeA;
		Vector3 end = b.vector / magnitudeB;
		Vector3 direction;
		if (start.Cross(end) == Vector3.Zero && start.Dot(end) < 0)
		{
			Vector3 axis = start.Cross(Mathf.Abs(start.Y) < .9f ? Vector3.Up : Vector3.Right).Normalized();
			direction = start.Rotated(axis, Mathf.Pi * t);
		}
		else
		{
			direction = start.Slerp(end, t);
		}
		float magnitude = Mathf.Lerp(magnitudeA, magnitudeB, t);
		return FromGDClass(direction * magnitude);
	}
	//public static Vector3 SlerpUnclamped(Vector3 a, Vector3 b, float t) => a.SlerpUnclamped(b, t);
	//public static Vector3 SmoothDamp(Vector3 current, Vector3 target, ref Vector3 currentVelocity, float smoothTime, float maxSpeed, float deltaTime) => current.SmoothDamp(target, ref currentVelocity, smoothTime, maxSpeed, deltaTime);
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 Floor(PTVector3 val) => FromGDClass(val.vector.Floor());
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 Ceil(PTVector3 val) => FromGDClass(val.vector.Ceil());
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 Round(PTVector3 val) => FromGDClass(val.vector.Round());
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 Abs(PTVector3 val) => FromGDClass(val.vector.Abs());
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 Sign(PTVector3 val) => FromGDClass(val.vector.Sign());
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 Rotated(PTVector3 val, PTVector3 axis, float angle) => FromGDClass(val.vector.Rotated(axis.vector, angle));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 LimitLength(PTVector3 val, float length) => FromGDClass(val.vector.LimitLength(length));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 Clamp(PTVector3 val, PTVector3 min, PTVector3 max) => FromGDClass(val.vector.Clamp(min.vector, max.vector));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 RadToDeg(PTVector3 val) => FromGDClass(val.vector.RadToDeg());
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector3 DegToRad(PTVector3 val) => FromGDClass(val.vector.DegToRad());
}

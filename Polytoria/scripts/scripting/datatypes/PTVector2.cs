// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using System;

namespace Polytoria.Scripting.Datatypes;

public class PTVector2 : IScriptGDObject
{
	Vector2 vector;

	[ScriptProperty] public float X { get => vector.X; set => vector.X = value; }
	[ScriptProperty] public float Y { get => vector.Y; set => vector.Y = value; }


	[ScriptProperty] public static PTVector2 Down => New(0, -1);
	[ScriptProperty] public static PTVector2 Left => New(-1, 0);
	[ScriptProperty] public static PTVector2 One => New(1, 1);
	[ScriptProperty] public static PTVector2 Zero => New(0, 0);
	[ScriptProperty] public static PTVector2 Right => New(1, 0);
	[ScriptProperty] public static PTVector2 Up => New(0, 1);
	[ScriptLegacyProperty("xAxis")] public static PTVector2 XAxis => New(1, 0);
	[ScriptLegacyProperty("yAxis")] public static PTVector2 YAxis => New(0, 1);

	private double Length => System.Math.Sqrt((double)X * X + (double)Y * Y);
	[ScriptProperty] public float Magnitude => (float)Length;
	[ScriptProperty, ScriptLegacyProperty("Unit")] public PTVector2 Normalized => Normalize(this);
	[ScriptProperty] public float SqrMagnitude => vector.LengthSquared();

	public static PTVector2 FromGDClass(Vector2 vec)
	{
		return new PTVector2()
		{
			vector = (Vector2)vec
		};
	}

	public object ToGDClass()
	{
		return vector;
	}

	[ScriptMethod]
	public static PTVector2 New()
	{
		return new()
		{
			X = 0,
			Y = 0,
		};
	}

	[ScriptMethod]
	public static PTVector2 New(float d)
	{
		return new()
		{
			X = d,
			Y = d,
		};
	}

	[ScriptMethod]
	public static PTVector2 New(float x, float y)
	{
		return new()
		{
			X = x,
			Y = y,
		};
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Add)]
	public static PTVector2 Add(PTVector2 a, PTVector2 b)
	{
		return FromGDClass(a.vector + b.vector);
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Sub)]
	public static PTVector2 Sub(PTVector2 a, PTVector2 b)
	{
		return FromGDClass(a.vector - b.vector);
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Mul)]
	public static PTVector2 MulVectorVector(PTVector2 a, PTVector2 b)
		=> FromGDClass(a.vector * b.vector);

	[ScriptMetamethod(ScriptObjectMetamethod.Mul)]
	public static PTVector2 MulVectorScalar(PTVector2 a, double scalar)
		=> FromGDClass(a.vector * (float)scalar);

	[ScriptMetamethod(ScriptObjectMetamethod.Mul)]
	public static PTVector2 MulScalarVector(double scalar, PTVector2 b)
		=> FromGDClass(b.vector * (float)scalar);

	[ScriptMetamethod(ScriptObjectMetamethod.Div)]
	public static PTVector2 Div(PTVector2 a, PTVector2 b) => FromGDClass(new Vector2(a.X / b.X, a.Y / b.Y));

	[ScriptMetamethod(ScriptObjectMetamethod.Div)]
	public static PTVector2 Div(PTVector2 a, double b)
	{
		return FromGDClass(a.vector / (float)b);
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Mod)]
	public static PTVector2 Mod(PTVector2 a, PTVector2 b)
	{
		return FromGDClass(new Vector2(
			a.vector.X % b.vector.X,
			a.vector.Y % b.vector.Y
		));
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Unm)]
	public static PTVector2 Unm(PTVector2 a)
	{
		return FromGDClass(-a.vector);
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Pow)]
	public static PTVector2 Pow(PTVector2 a, PTVector2 b)
	{
		return FromGDClass(new Vector2(
			(float)Math.Pow(a.vector.X, b.vector.X),
			(float)Math.Pow(a.vector.Y, b.vector.Y)
		));
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Eq)]
	public static bool Eq(PTVector2 a, PTVector2 b)
	{
		return a.vector == b.vector;
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Lt)]
	public static bool Lt(PTVector2 a, PTVector2 b)
	{
		return a.vector.LengthSquared() < b.vector.LengthSquared();
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Le)]
	public static bool Le(PTVector2 a, PTVector2 b)
	{
		return a.vector.LengthSquared() <= b.vector.LengthSquared();
	}

	[ScriptMetamethod(ScriptObjectMetamethod.Len)]
	public static double Len(PTVector2 a)
	{
		return a.Length;
	}

	[ScriptMetamethod(ScriptObjectMetamethod.ToString)]
	public static string ToString(PTVector2? v)
	{
		if (v == null) return "<Vector2>";
		return $"<Vector2:({v.vector.X}, {v.vector.Y})>";
	}

	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static float Angle(PTVector2 from, PTVector2 to) => from.vector.AngleTo(to.vector);
	[ScriptMethod("RobloxAngle", ConvertParamsToGD = false, SemiStatic = true), ScriptLegacyMethod("Angle", ConvertParamsToGD = false)]
	public static float RobloxAngle(PTVector2 from, PTVector2 to, bool isSigned = false)
	{
		float angle = from.vector.AngleTo(to.vector);
		return isSigned ? angle : Math.Abs(angle);
	}
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static float Cross(PTVector2 lhs, PTVector2 rhs) => lhs.vector.Cross(rhs.vector);
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static float Distance(PTVector2 a, PTVector2 b) => a.vector.DistanceTo(b.vector);
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static float SqrDistance(PTVector2 a, PTVector2 b) => a.vector.DistanceSquaredTo(b.vector);
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static float Dot(PTVector2 lhs, PTVector2 rhs) => lhs.vector.Dot(rhs.vector);
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)]
	public static PTVector2 Lerp(PTVector2 a, PTVector2 b, float t)
	{
		static float Component(float from, float to, float alpha) => (float)(from + ((double)to - from) * alpha);
		return New(Component(a.X, b.X, t), Component(a.Y, b.Y, t));
	}
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector2 Max(PTVector2 lhs, PTVector2 rhs) => FromGDClass(lhs.vector.Max(rhs.vector));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector2 Min(PTVector2 lhs, PTVector2 rhs) => FromGDClass(lhs.vector.Min(rhs.vector));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector2 MoveTowards(PTVector2 current, PTVector2 target, float maxDistanceDelta) => FromGDClass(current.vector.MoveToward(target.vector, maxDistanceDelta));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)]
	public static PTVector2 Normalize(PTVector2 value)
	{
		double length = value.Length;
		return length == 0 ? Zero : New((float)(value.X / length), (float)(value.Y / length));
	}
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)]
	public static PTVector2 Project(PTVector2 vector, PTVector2 onNormal)
	{
		double x = onNormal.X, y = onNormal.Y;
		double squared = x * x + y * y;
		if (squared == 0) return Zero;
		double scale = (vector.X * x + vector.Y * y) / squared;
		return New((float)(x * scale), (float)(y * scale));
	}
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector2 Reflect(PTVector2 inDirection, PTVector2 inNormal) => FromGDClass(inDirection.vector.Bounce(inNormal.vector));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector2 Slerp(PTVector2 a, PTVector2 b, float t) => FromGDClass(a.vector.Slerp(b.vector, t));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector2 Floor(PTVector2 val) => FromGDClass(val.vector.Floor());
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector2 Ceil(PTVector2 val) => FromGDClass(val.vector.Ceil());
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector2 Round(PTVector2 val) => FromGDClass(val.vector.Round());
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector2 Abs(PTVector2 val) => FromGDClass(val.vector.Abs());
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector2 Sign(PTVector2 val) => FromGDClass(val.vector.Sign());
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector2 Clamp(PTVector2 val, PTVector2 min, PTVector2 max) => FromGDClass(val.vector.Clamp(min.vector, max.vector));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector2 ProjectOnPlane(PTVector2 vector, PTVector2 planeNormal) => FromGDClass(vector.vector.Slide(planeNormal.vector.Normalized()));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector2 Rotated(PTVector2 val, float angle) => FromGDClass(val.vector.Rotated(angle));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)] public static PTVector2 LimitLength(PTVector2 val, float length) => FromGDClass(val.vector.LimitLength(length));
	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)]
	public static PTVector2 RadToDeg(PTVector2 val) => FromGDClass(new()
	{
		X = Mathf.RadToDeg(val.X),
		Y = Mathf.RadToDeg(val.Y),
	});

	[ScriptMethod(ConvertParamsToGD = false, SemiStatic = true)]
	public static PTVector2 DegToRad(PTVector2 val) => FromGDClass(new()
	{
		X = Mathf.DegToRad(val.X),
		Y = Mathf.DegToRad(val.Y),
	});
}

// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Attributes;
using Polytoria.Client.Settings;
using Polytoria.Shared.Settings;
using Polytoria.Compatibility.Roblox;
using Polytoria.Utils;
using System;

#if CREATOR
using Polytoria.Creator;
using Polytoria.Creator.Settings;
#endif
using Polytoria.Shared;
using ObsoleteAttribute = Polytoria.Attributes.ObsoleteAttribute;

namespace Polytoria.Datamodel;

[Static("Lighting")]
public sealed partial class Lighting : Instance
{
	private static bool IsFiniteColor(Color color) => float.IsFinite(color.R) && float.IsFinite(color.G)
		&& float.IsFinite(color.B) && float.IsFinite(color.A);
	private double _clockTime = 14;
	private Color _robloxAmbient = new(.5f, .5f, .5f);
	private Color _robloxOutdoorAmbient = new(.5f, .5f, .5f);
	private Color _robloxColorShiftBottom = Colors.Black;
	private Color _robloxColorShiftTop = Colors.Black;
	private float _robloxGeographicLatitude = 41.733f;
	private int _robloxLightingTechnology = -1;

	[Editable, SyncVar(ServerOnly = true)]
	public int RobloxLightingTechnologyValue
	{
		get => _robloxLightingTechnology;
		set
		{
			if (value != 4 || value == _robloxLightingTechnology) return;
			_robloxLightingTechnology = value;
			ApplyRobloxLightingTechnology();
			OnPropertyChanged();
		}
	}

	[ScriptLegacyProperty("Technology")]
	public RobloxEnumItem RobloxLightingTechnology =>
		RobloxEnumLibrary.TryResolveValue("Technology", Math.Max(0, _robloxLightingTechnology), out var item)
			? item! : throw new InvalidOperationException("Technology enum is unavailable.");

	private void ApplyRobloxLightingTechnology()
	{
		if (_robloxLightingTechnology != 4 || environment == null) return;
		environment.ReflectedLightSource = Godot.Environment.ReflectionSource.Sky;
		if (Sun.GDLight is DirectionalLight3D sun)
		{
			sun.DirectionalShadowMode = DirectionalLight3D.ShadowMode.Parallel4Splits;
			sun.DirectionalShadowBlendSplits = true;
		}
	}

	[Editable, ScriptProperty]
	public double ClockTime
	{
		get => _clockTime;
		set
		{
			_clockTime = RobloxLightingClock.WrapHours(value);
			if (_worldEnv != null) UpdateRobloxSun();
			OnPropertyChanged();
			OnPropertyChanged(nameof(TimeOfDay));
		}
	}

	[Editable, ScriptProperty]
	public string TimeOfDay { get => RobloxLightingClock.Format(_clockTime); set => ClockTime = RobloxLightingClock.Parse(value); }

	[Editable, ScriptLegacyProperty("Ambient")]
	public Color RobloxAmbient { get => _robloxAmbient; set { if (!IsFiniteColor(value)) return; _robloxAmbient = value; ApplyRobloxAmbient(); OnPropertyChanged(); } }

	[Editable, ScriptLegacyProperty("OutdoorAmbient")]
	public Color RobloxOutdoorAmbient { get => _robloxOutdoorAmbient; set { if (!IsFiniteColor(value)) return; _robloxOutdoorAmbient = value; ApplyRobloxAmbient(); OnPropertyChanged(); } }

	[Editable, ScriptLegacyProperty("Brightness")]
	public float RobloxBrightness { get => SunBrightness; set => SunBrightness = value; }

	[Editable, ScriptLegacyProperty("FogStart")]
	public float RobloxFogStart { get => FogStartDistance; set { if (!float.IsFinite(value)) return; FogStartDistance = value; RefreshRobloxFog(); } }

	[Editable, ScriptLegacyProperty("FogEnd")]
	public float RobloxFogEnd { get => FogEndDistance; set { if (!float.IsFinite(value)) return; FogEndDistance = value; RefreshRobloxFog(); } }

	private void RefreshRobloxFog() => FogEnabled = FogStartDistance < FogEndDistance && FogEndDistance < 100000;

	[Editable, ScriptLegacyProperty("GlobalShadows")]
	public bool RobloxGlobalShadows { get => Shadows; set => Shadows = value; }

	[Editable, ScriptLegacyProperty("GeographicLatitude")]
	public float RobloxGeographicLatitude
	{
		get => _robloxGeographicLatitude;
		set { if (!float.IsFinite(value)) return; _robloxGeographicLatitude = Mathf.Clamp(value, -90, 90); UpdateRobloxSun(); OnPropertyChanged(); }
	}

	[Editable, ScriptLegacyProperty("ColorShift_Bottom")]
	public Color RobloxColorShiftBottom { get => _robloxColorShiftBottom; set { if (!IsFiniteColor(value)) return; _robloxColorShiftBottom = value; ApplyRobloxSunColor(); OnPropertyChanged(); } }

	[Editable, ScriptLegacyProperty("ColorShift_Top")]
	public Color RobloxColorShiftTop { get => _robloxColorShiftTop; set { if (!IsFiniteColor(value)) return; _robloxColorShiftTop = value; ApplyRobloxSunColor(); OnPropertyChanged(); } }

	private void UpdateRobloxSun()
	{
		if (_worldEnv == null) return;
		Sun.Rotation = RobloxSunRotation();
	}

	private Vector3 RobloxSunRotation() => new((float)(_clockTime * 15 - 90), -330, _robloxGeographicLatitude - 41.733f);

	[ScriptLegacyMethod("GetSunDirection")]
	public Polytoria.Scripting.Datatypes.PTVector3 RobloxGetSunDirection()
	{
		// SunLight rotates its Godot light by 180 degrees around Y.
		Vector3 direction = -Basis.FromEuler(RobloxSunRotation().DegToRad()).Z;
		return Polytoria.Scripting.Datatypes.PTVector3.FromGDClass(RobloxCFrame.ToRoblox(direction));
	}

	private void ApplyRobloxAmbient()
	{
		if (environment == null) return;
		AmbientSource = AmbientSourceEnum.Color;
		AmbientColor = _robloxAmbient.Lerp(_robloxOutdoorAmbient, .5f);
	}

	private void ApplyRobloxSunColor()
	{
		if (_worldEnv == null) return;
		Color shift = _robloxColorShiftBottom.Lerp(_robloxColorShiftTop, .5f);
		SunColor = new Color(Mathf.Clamp(1 + shift.R, 0, 2), Mathf.Clamp(1 + shift.G, 0, 2), Mathf.Clamp(1 + shift.B, 0, 2));
	}

	[ScriptLegacyMethod("GetMinutesAfterMidnight")]
	public double RobloxGetMinutesAfterMidnight() => ClockTime * 60;

	[ScriptLegacyMethod("SetMinutesAfterMidnight")]
	public void RobloxSetMinutesAfterMidnight(double minutes) => ClockTime = minutes / 60;

	[ScriptLegacyMethod("getMinutesAfterMidnight")]
	public double RobloxGetMinutesAfterMidnightLower() => RobloxGetMinutesAfterMidnight();

	[ScriptLegacyMethod("setMinutesAfterMidnight")]
	public void RobloxSetMinutesAfterMidnightLower(double minutes) => RobloxSetMinutesAfterMidnight(minutes);

	private WorldEnvironment _worldEnv = null!;
	internal Godot.Environment environment = null!;
	private Godot.Sky _sky = null!;

	private SkyboxEnum _skybox;

	public bool CustomSkyApplied { get; private set; }
	private Sky? _currentSky;

	public override Node CreateGDNode()
	{
		return Globals.LoadNetworkedObjectScene(ClassName)!;
	}

	public override void Init()
	{
		_worldEnv = (WorldEnvironment)GDNode;
		environment = _worldEnv.Environment;
		_sky = environment.Sky;

#if CREATOR
		if (CreatorSettingsService.Instance != null)
		{
			ApplyGraphicsSettings(CreatorSettingsService.Instance);
		}
		else
#endif
		{
			ApplyGraphicsSettings(ClientSettingsService.Instance);
		}


		UpdateSkybox();
		ApplyRobloxLightingTechnology();

		base.Init();
	}

	public override void PreDelete()
	{
		base.PreDelete();
	}

	public void ApplyGraphicsSettings(ISettingsContext settings)
	{
		bool mobile = Globals.IsMobileBuild;

		bool glow = settings.Get<bool>(SharedSettingKeys.PostProcessing.Glow);
		bool ssao = settings.Get<bool>(SharedSettingKeys.PostProcessing.Ssao);
		bool ssr = settings.Get<bool>(SharedSettingKeys.PostProcessing.Ssr);
		bool ssil = settings.Get<bool>(SharedSettingKeys.PostProcessing.Ssil);
		bool sdfgi = settings.Get<bool>(SharedSettingKeys.PostProcessing.Sdfgi);

		if (mobile)
		{
			glow = false;
			ssao = false;
			ssr = false;
			ssil = false;
			sdfgi = false;
		}

		environment.GlowEnabled = glow;
		environment.SsaoEnabled = ssao;
		environment.SsrEnabled = ssr;
		environment.SsilEnabled = ssil;
		environment.SdfgiEnabled = sdfgi;

		environment.SdfgiCascades = settings.Get<int>(SharedSettingKeys.PostProcessing.SdfgiCascades);
		environment.SdfgiMinCellSize = settings.Get<float>(SharedSettingKeys.PostProcessing.SdfgiCellSize);
		environment.SsilRadius = settings.Get<float>(SharedSettingKeys.PostProcessing.SsilRadius);
	}

	public void ApplySky(Sky sky)
	{
		if (sky.IsHidden) return;
		CustomSkyApplied = true;
		_sky.SkyMaterial = sky.SkyMaterial;
		_currentSky = sky;
	}

	public void RemoveSky(Sky sky)
	{
		if (_currentSky != sky) { return; }
		CustomSkyApplied = false;
		UpdateSkybox();
	}

	public void UpdateSkybox()
	{
		if (CustomSkyApplied)
		{
			return;
		}
		_sky.SkyMaterial = Globals.LoadSkybox(_skybox.ToString());
	}

	[Editable, ScriptProperty]
	public SkyboxEnum Skybox
	{
		get => _skybox;
		set
		{
			_skybox = value;
			UpdateSkybox();
		}
	}

	private AmbientSourceEnum _ambientSource;
	private Color _ambientColor;
	private bool _fogEnabled;
	private Color _fogColor;
	private float _fogStartDistance;
	private float _fogEndDistance;

	[Editable, ScriptProperty]
	public AmbientSourceEnum AmbientSource
	{
		get => _ambientSource;
		set
		{
			_ambientSource = value;
			environment.AmbientLightSource = value == AmbientSourceEnum.Skybox
				? Godot.Environment.AmbientSource.Bg
				: Godot.Environment.AmbientSource.Color;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Color AmbientColor
	{
		get => _ambientColor;
		set
		{
			if (!IsFiniteColor(value)) return;
			_ambientColor = value;
			environment.AmbientLightColor = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public bool FogEnabled
	{
		get => _fogEnabled;
		set
		{
			_fogEnabled = value;
			environment.FogEnabled = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public Color FogColor
	{
		get => _fogColor;
		set
		{
			if (!IsFiniteColor(value)) return;
			_fogColor = value;
			environment.FogLightColor = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float FogStartDistance
	{
		get => _fogStartDistance;
		set
		{
			if (!float.IsFinite(value)) return;
			_fogStartDistance = value;
			environment.FogDepthBegin = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty]
	public float FogEndDistance
	{
		get => _fogEndDistance;
		set
		{
			if (!float.IsFinite(value)) return;
			_fogEndDistance = value;
			environment.FogDepthEnd = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, Obsolete("Replaced with SunLight.Brightness")]
	public float SunBrightness
	{
		get => Sun.Brightness;
		set
		{
			if (!float.IsFinite(value)) return;
			Sun.Brightness = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, Obsolete("Replaced with SunLight.Color")]
	public Color SunColor
	{
		get => Sun.Color;
		set
		{
			if (!IsFiniteColor(value)) return;
			Sun.Color = value;
			OnPropertyChanged();
		}
	}

	[Editable, ScriptProperty, Obsolete("Replaced with SunLight.Shadows")]
	public bool Shadows
	{
		get => Sun.Shadows;
		set
		{
			Sun.Shadows = value;
			OnPropertyChanged();
		}
	}


	public SunLight Sun
	{
		get
		{
			SunLight? sun = FindChild<SunLight>("SunLight");

			if (sun == null)
			{
				sun = Globals.LoadInstance<SunLight>(Root);
				sun.Parent = this;
			}

			return sun;
		}
	}

	[ScriptEnum("SkyboxPreset")]
	public enum SkyboxEnum
	{
		Day1,
		Day2,
		Day3,
		Day4,
		Day5,
		Day6,
		Day7,
		Morning1,
		Morning2,
		Morning3,
		Morning4,
		Night1,
		Night2,
		Night3,
		Night4,
		Night5,
		Sunset1,
		Sunset2,
		Sunset3,
		Sunset4,
		Sunset5
	}

	[ScriptEnum]
	public enum AmbientSourceEnum
	{
		Skybox,
		Color
	}
}

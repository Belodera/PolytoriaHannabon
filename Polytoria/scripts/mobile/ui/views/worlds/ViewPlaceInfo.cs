// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using Godot;
using Polytoria.Schemas.API;
using Polytoria.Shared;
using Polytoria.Utils;
using System;

namespace Polytoria.Mobile.UI;

public partial class ViewPlaceInfo : MobileViewBase
{
	[Export] private Button _playButton = null!;
	[Export] private Label _genreLabel = null!;
	[Export] private Label _placeNameLabel = null!;
	[Export] private Label _creatorNameLabel = null!;
	[Export] private TextureRect _thumbnailRect = null!;
	[Export] private Control _thumbnailGradient = null!;

	private int _worldID;
	private int _showRequestID;
	private IDisposable? _loadingLease;
	private APIPlaceInfo _placeInfo;

	public override void _Ready()
	{
		_playButton.Pressed += OnPlayButtonPressed;
	}

	private void OnPlayButtonPressed()
	{
		MobileUI.Singleton.LaunchGame(_worldID);
	}

	public override async void ShowView(object? args)
	{
		base.ShowView(args);
		int requestID = ++_showRequestID;
		_worldID = args is int worldID ? worldID : 0;
		_genreLabel.Text = "";
		_placeNameLabel.Text = "";
		_creatorNameLabel.Text = "";

		IDisposable loadingLease = MobileUI.Singleton.LoadingScreen.AcquireScreen();
		_loadingLease = loadingLease;
		try
		{
			_placeInfo = await PolyAPI.GetWorldFromID(_worldID);
			if (requestID != _showRequestID || !GodotObject.IsInstanceValid(this)) return;

			_genreLabel.Text = _placeInfo.Genre;
			_placeNameLabel.Text = _placeInfo.Name;
			_creatorNameLabel.Text = "By " + _placeInfo.Creator.Name;
		}
		catch (Exception ex)
		{
			if (requestID == _showRequestID && GodotObject.IsInstanceValid(this) && IsInsideTree())
			{
				PT.PrintErr(ex);
				_placeNameLabel.Text = "Unable to load place";
			}
		}
		finally
		{
			loadingLease.Dispose();
			if (ReferenceEquals(_loadingLease, loadingLease))
				_loadingLease = null;
		}
	}

	public override void HideView()
	{
		_showRequestID++;
		_loadingLease?.Dispose();
		_loadingLease = null;
		base.HideView();
	}
}

// This Source Code Form is subject to the terms of the Mozilla Public
// License, v. 2.0. If a copy of the MPL was not distributed with this
// file, You can obtain one at https://mozilla.org/MPL/2.0/.

using System;
using System.IO;

namespace Polytoria.Utils;

public static class PathUtils
{
	public static bool IsPathInsideDirectory(string path, string directory)
	{
		try
		{
			// Resolve path relative to directory
			string normalizedDirectory = directory.Replace('\\', '/');
			string fullPath = Path.GetFullPath(Path.Combine(normalizedDirectory, path.Replace('\\', '/'))).SanitizePath();
			string fullDirectory = Path.GetFullPath(normalizedDirectory).SanitizePath();
			StringComparison pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
			if (string.Equals(fullPath, fullDirectory, pathComparison))
				return true;

			string directoryPrefix = fullDirectory.EndsWith('/') ? fullDirectory : fullDirectory + "/";
			return fullPath.StartsWith(directoryPrefix, pathComparison);
		}
		catch
		{
			// Invalid path format
			return false;
		}
	}
}

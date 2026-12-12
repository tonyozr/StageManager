using StageManager.Native.Window;
using System;
using System.Collections.Generic;

namespace StageManager
{
	/// <summary>
	/// Animates the windows when the current scene changes
	/// </summary>
	public interface ISceneTransition
	{
		/// <summary>
		/// Called before anything changed. Afterwards the outgoing windows are hidden immediately.
		/// </summary>
		void Prepare(IReadOnlyList<IWindow> incoming, IReadOnlyList<IWindow> outgoing);

		/// <summary>
		/// Called after the current scene was changed
		/// </summary>
		/// <param name="show">
		/// Has to be called for every incoming window to finally show it.
		/// Returns false if the window must not be shown anymore because the scene was changed again.
		/// </param>
		void Run(Func<IWindow, bool> show);
	}
}

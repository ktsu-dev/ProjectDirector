// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector;

using Hexa.NET.ImGui;

using ktsu.ImGuiCredentialPopups;

/// <summary>
/// Asks for a GitHub owner's personal access token without showing it.
/// </summary>
/// <remarks>
/// The prompt used to be a plain <c>InputString</c>, which drew the token in clear text while it was
/// typed or pasted, visible to anyone watching a screen share or recording, and cut it off at 99
/// bytes. <see cref="TokenPopup"/> masks the field, takes up to 4096 bytes and clears it on confirm
/// and on dismiss. An empty field can still be confirmed, because storing an empty token is how a
/// stored token is removed, and the prompt says so.
/// </remarks>
internal sealed class OwnerTokenPopup : TokenPopup
{
	/// <summary>
	/// The line under the field explaining how to remove a stored token.
	/// </summary>
	internal const string RemoveHint = "Leave the field empty and press OK to remove the stored token.";

	/// <summary>
	/// Gets whether OK and Enter confirm: always, since an empty token removes the stored one.
	/// </summary>
	protected override bool CanConfirm => true;

	/// <inheritdoc/>
	protected override bool ShowEdit()
	{
		bool entered = base.ShowEdit();
		ImGui.TextDisabled(RemoveHint);
		return entered;
	}
}

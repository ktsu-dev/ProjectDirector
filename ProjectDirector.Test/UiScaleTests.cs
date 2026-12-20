// Copyright (c) 2023-2026 ktsu-dev contributors

namespace ktsu.ProjectDirector.Test;

using Microsoft.VisualStudio.TestTools.UnitTesting;

/// <summary>
/// Tests how a saved UI scale is brought into the range ImGui.App accepts before it is restored.
/// </summary>
[TestClass]
public sealed class UiScaleTests
{
	[TestMethod]
	[DataRow(1f, 1f)]
	[DataRow(1.5f, 1.5f)]
	[DataRow(0.1f, 0.5f)]
	[DataRow(10f, 3f)]
	[DataRow(float.NaN, 1f)]
	[DataRow(float.PositiveInfinity, 1f)]
	public void RestorableScale_KeepsTheScaleWithinTheRangeImGuiAppAccepts(float saved, float expected) =>
		Assert.AreEqual(expected, ProjectDirector.RestorableScale(saved));
}

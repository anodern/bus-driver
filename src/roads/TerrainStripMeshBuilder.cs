using System;
using BusDriver.Core;
using BusDriver.Core.fs;
using BusDriver.Core.terrain;
using Godot;

namespace BusDriver;

public static class TerrainStripMeshBuilder
{
	public static int ResolveRowCount(MbdFile mbd, MbdFile.Road road, bool isLeft, MbdFile.RoadData sideData)
	{
		return RoadTerrainAdjacency.ResolveLinkedRowCount(mbd, road, isLeft, sideData);
	}

	public static int ResolveRowCount(MbdFile.RoadData sideData)
	{
		return TerrainRowLayout.ResolveRowCount(sideData.terrQuad);
	}

	public static int ResolvePrefabRowCount(MbdFile.PrefabTerrain terrain)
	{
		return terrain.terrQuad;
	}

	public static void AppendCrossSection(MeshAccumulator mesh, Vector3 edgePos, Vector3 right, bool lateralPositive, TerrainCrossSectionRow[] rows)
	{
		mesh.Add(edgePos);
		mesh.AddUv(new Vector2(edgePos.X * 0.5f, edgePos.Z * 0.5f));
		float num = (lateralPositive ? 1f : (-1f));
		for (int i = 0; i < rows.Length; i++)
		{
			TerrainCrossSectionRow terrainCrossSectionRow = rows[i];
			Vector3 vertex = edgePos + num * terrainCrossSectionRow.LateralDistance * right + terrainCrossSectionRow.HeightY * Vector3.Up;
			mesh.Add(vertex);
			mesh.AddUv(new Vector2(vertex.X * 0.5f, vertex.Z * 0.5f));
		}
	}

	public static void ConnectStripColumns(MeshAccumulator mesh, int rowCount, int columnIndex, int baseVertex)
	{
		if (rowCount <= 0 || columnIndex <= 0)
		{
			return;
		}
		int vertexCount = mesh.VertexCount;
		for (int i = 1; i <= rowCount; i++)
		{
			int num = baseVertex + i + columnIndex * (rowCount + 1);
			int a = num;
			int b = num - 1;
			int num2 = num - rowCount - 2;
			int num3 = num - rowCount - 1;
			if (IsValidQuad(vertexCount, a, b, num2, num3))
			{
				mesh.AddTriangle(a, b, num2);
				mesh.AddTriangle(a, num2, num3);
			}
		}
	}

	public static void ConnectStripColumnsMirrored(MeshAccumulator mesh, int rowCount, int columnIndex, int baseVertex)
	{
		if (rowCount <= 0 || columnIndex <= 0)
		{
			return;
		}
		int vertexCount = mesh.VertexCount;
		for (int i = 1; i <= rowCount; i++)
		{
			int num = baseVertex + i + columnIndex * (rowCount + 1);
			int a = num;
			int num2 = num - 1;
			int num3 = num - rowCount - 2;
			int num4 = num - rowCount - 1;
			if (IsValidQuad(vertexCount, a, num2, num3, num4))
			{
				mesh.AddTriangle(a, num3, num2);
				mesh.AddTriangle(a, num4, num3);
			}
		}
	}

	private static bool IsValidQuad(int vertexCount, int a, int b, int c, int d)
	{
		return a >= 0 && b >= 0 && c >= 0 && d >= 0 && a < vertexCount && b < vertexCount && c < vertexCount && d < vertexCount;
	}

	public static TerrainCrossSectionRow[] BuildCrossSection(MbdFile mbd, MbdFile.Road road, uint originIndex, bool isLeft, int columnIndex, int segmentColumns, int rowCount, TerrainProfile profile, float terrCoef, MbdFile.RoadData sideData, TerrainCrossSectionFrame noiseFrame, float backwardBaseBias = 0f, float backwardHeightBias = 0f)
	{
		RoadTerrainAdjacency.SideTerrain backwardSide = RoadTerrainAdjacency.GetBackwardSide(mbd, road, isLeft);
		RoadTerrainAdjacency.SideTerrain forwardSide = RoadTerrainAdjacency.GetForwardSide(mbd, road, isLeft);
		int transitionColumns = TerrainTransitionResolver.GetTransitionColumns(road.flag, isLeft);
		TerrainNoiseLevel terrainNoiseLevel = TerrainNoiseSampler.Resolve(road.flag, isLeft);
		float num = TerrainStripSampler.ResolveSideHeightOffset(sideData);
		if (columnIndex == 0)
		{
			TerrainNoiseLevel noise = (backwardSide.IsValid ? backwardSide.Noise : terrainNoiseLevel);
			TerrainCrossSectionFrame noiseFrame2 = ShiftNoiseFrame(noiseFrame, backwardBaseBias);
			TerrainCrossSectionRow[] array = TerrainBoundarySampler.SampleBackwardAnchor(backwardSide, profile, terrCoef, rowCount, num, sideData.terrQuad, noise, noiseFrame2);
			ApplyBackwardBaseBias(array, backwardBaseBias);
			ApplyBackwardHeightBias(array, backwardHeightBias);
			return array;
		}
		if (forwardSide.IsPrefab)
		{
			int forwardStartColumn = TerrainTransitionResolver.GetForwardStartColumn(segmentColumns, transitionColumns);
			if (columnIndex >= forwardStartColumn)
			{
				float forwardHeightFactor = TerrainTransitionResolver.GetForwardHeightFactor(columnIndex, forwardStartColumn, segmentColumns);
				float forwardLateralFactor = TerrainTransitionResolver.GetForwardLateralFactor(columnIndex, forwardStartColumn, segmentColumns);
				return TerrainStripSampler.SampleCrossSection(profile, terrCoef, rowCount, num, terrainNoiseLevel, noiseFrame, forwardSide.Profile, forwardSide.Coef, forwardHeightFactor, forwardLateralFactor, 0f, forwardSide.RowCount, sideData.terrQuad);
			}
		}
		if (backwardSide.IsValid && columnIndex < transitionColumns)
		{
			float backwardHeightFactor = TerrainTransitionResolver.GetBackwardHeightFactor(columnIndex, transitionColumns);
			float backwardLateralFactor = TerrainTransitionResolver.GetBackwardLateralFactor(columnIndex, transitionColumns);
			float num2 = backwardBaseBias * (1f - backwardLateralFactor);
			float bias = backwardHeightBias * (1f - backwardHeightFactor);
			TerrainCrossSectionFrame noiseFrame3 = ShiftNoiseFrame(noiseFrame, num2);
			TerrainCrossSectionRow[] array2 = TerrainStripSampler.SampleCrossSection(profile, terrCoef, rowCount, num, terrainNoiseLevel, noiseFrame3, backwardSide.Profile, backwardSide.Coef, backwardHeightFactor, backwardLateralFactor, 0f, backwardSide.RowCount, sideData.terrQuad);
			ApplyBackwardBaseBias(array2, num2);
			ApplyBackwardHeightBias(array2, bias);
			return array2;
		}
		return TerrainStripSampler.SampleCrossSection(profile, terrCoef, rowCount, num, terrainNoiseLevel, noiseFrame, null, 0f, 1f, 1f, 0f, -1, sideData.terrQuad);
	}

	private static TerrainCrossSectionFrame ShiftNoiseFrame(TerrainCrossSectionFrame frame, float lateralShift)
	{
		if (MathF.Abs(lateralShift) < 0.0001f)
		{
			return frame;
		}
		float lateralSign = frame.LateralSign;
		return new TerrainCrossSectionFrame {
			Anchor = new Vec3(frame.Anchor.x + frame.LateralDir.x * lateralShift * lateralSign, frame.Anchor.y, frame.Anchor.z + frame.LateralDir.z * lateralShift * lateralSign),
			LateralDir = frame.LateralDir,
			LateralSign = lateralSign,
		};
	}

	private static void ApplyBackwardBaseBias(TerrainCrossSectionRow[] rows, float bias)
	{
		if (!(MathF.Abs(bias) < 0.0001f))
		{
			for (int i = 0; i < rows.Length; i++)
			{
				rows[i] = new TerrainCrossSectionRow
				{
					LateralDistance = rows[i].LateralDistance + bias,
					HeightY = rows[i].HeightY
				};
			}
		}
	}

	private static void ApplyBackwardHeightBias(TerrainCrossSectionRow[] rows, float bias)
	{
		if (!(MathF.Abs(bias) < 0.0001f))
		{
			for (int i = 0; i < rows.Length; i++)
			{
				rows[i] = new TerrainCrossSectionRow
				{
					LateralDistance = rows[i].LateralDistance,
					HeightY = rows[i].HeightY + bias
				};
			}
		}
	}
}

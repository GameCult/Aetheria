using System;
using System.Collections.Generic;
using System.Linq;
using DataStructures.ViliWonka.Heap;
using CultMath;
using static CultMath.math;
using float2 = CultMath.float2;
using Random = CultMath.Random;

public static class WeightedSampleElimination
{
	private static float2 boundsMin = float2.zero;			// The minimum bounds of the sampling domain
	private static float2 boundsMax = float2(1);			// The maximum bounds of the sampling domain

	// Returns the minimum bounds of the sampling domain.
	// The sampling domain boundaries are used for tiling and computing the maximum possible
	// Poisson disk radius for the sampling domain. The default boundaries are between 0 and 1.
	public static float2 BoundsMin => boundsMin;

	// Returns the maximum bounds of the sampling domain.
	// The sampling domain boundaries are used for tiling and computing the maximum possible
	// Poisson disk radius for the sampling domain. The default boundaries are between 0 and 1.
	public static float2 BoundsMax => boundsMax;

	// This is the main method that uses weighted sample elimination for selecting a subset of samples
	// with blue noise (Poisson disk) characteristics from a given input sample set (inputPoints). 
	// The selected samples are copied to outputPoints. The output size must be smaller than the input size.
	// 
	// If the progressive parameter is true, the output sample points are ordered for progressive sampling,
	// such that when the samples are introduced one by one in this order, each subset in the sequence
	// exhibits blue noise characteristics.
	// 
	// The d_max parameter defines radius within which the weight function is non-zero.
	// 
	// The weight function is the crucial component of weighted sample elimination. It computes the weight
	// of a sample point based on the placement of its neighbors within d_max radius. The weight function
	// must have the following form:
	//
	// float weightFunction( float2 p0, float2 p1, float dist2, float dmax, float density )
	//
	// The arguments p0 and p1 are the two neighboring points, dist2 is the square of the Euclidean distance 
	// between these two points, and d_max is the current radius for the weight function.
	// Note that if the progressive parameter is on, the d_max value sent to the weight function can be
	// different than the d_max value passed to this method.
	public static void Eliminate (
		float2[] inputPoints, 
		float2[] outputPoints,
		Func<float2, float2, float, float, float, float> weightFunction,
		Func<float2, float> densityFunction,
		float d_max = 0)
	{
		if ( d_max < .001f ) d_max = 2 * GetMaxPoissonDiskRadius( outputPoints.Length );
		DoEliminate( inputPoints, outputPoints, d_max, weightFunction, densityFunction );
	}

	public static void Eliminate(
		float2[] inputPoints, 
		float2[] outputPoints,
		Func<float2, float> densityFunc = null, 
		float d_max = 0)
	{
		if (densityFunc == null) densityFunc = v => 1;
		if ( d_max < .001f ) d_max = 2 * GetMaxPoissonDiskRadius( outputPoints.Length );
		Eliminate( inputPoints, outputPoints, (p0, p1, d2, dmax, density) => 
		{
			float d = sqrt(d2);
			return pow( 1 - d / dmax, 5 + 6 * density );
		}, densityFunc, d_max);
	}

	public static float2[] GeneratePoints(int count, ref Random random, Func<float2, float> density = null, Func<float2, float> envelope = null, Action<string> progressCallback = null)
	{
		if (count <= 0) return Array.Empty<float2>();
		if (density == null) density = v => .5f;
		if (envelope == null) envelope = v => 1;
		var inputSamples = new float2[count * 8];
		var sample = 0;
		var accumulator = 0f;
		const int maxMissesPerSample = 10_000;
		var misses = 0;
		while (sample < inputSamples.Length)
		{
			var v = random.NextFloat2();
			var delta = pow(saturate(density(v)), 2f) * saturate(envelope(v));
			if (delta > 0f && !float.IsInfinity(delta))
				accumulator += delta;
			if (accumulator > .5f)
			{
				accumulator = 0;
				misses = 0;
				inputSamples[sample++] = v;
				progressCallback?.Invoke($"Generating Samples: {sample} / {inputSamples.Length}");
			}
			else if (++misses >= maxMissesPerSample)
			{
				break;
			}
		}
		if (sample < count) return Array.Empty<float2>();
		var candidates = sample == inputSamples.Length ? inputSamples : inputSamples.Take(sample).ToArray();
		var outputSamples = new float2[count];
		progressCallback?.Invoke("Eliminating Samples");
		Eliminate(candidates, outputSamples, density);
		return outputSamples;
	}

	// Returns the maximum possible Poisson disk radius in the given dimensions for the given sampleCount
	// to spread over the given domainSize. If the domainSize argument is zero or negative, it is computed
	// as the area or N-dimensional volume of the box defined by the minimum and maximum bounds.
	// This method is used for the default weight function.
	static float GetMaxPoissonDiskRadius( int sampleCount )
	{
		var domainSize = boundsMax[0] - boundsMin[0];
		domainSize *= domainSize;
		float sampleArea = domainSize / sampleCount;
		return sqrt( sampleArea / ( 2 * sqrt(3) ) );
	}

	// This is the method that performs weighted sample elimination.
	static void DoEliminate( 
		float2[]         inputPoints, 
		float2[]         outputPoints, 
		float            d_max,
		Func<float2, float2, float, float, float, float>   weightFunction,
		Func<float2, float> density
		)
	{
		var grid = new Grid2D(inputPoints, d_max);

		// Assign weights to each sample
		float[] weights = new float[inputPoints.Length];
		float[] densities = new float[inputPoints.Length];
		for (int i = 0; i < inputPoints.Length; i++)
		{
			var point = inputPoints[i];
			densities[i] += density(point);
			foreach (var (qi, d2) in grid.Radius(inputPoints[i]))
			{
				var otherPoint = inputPoints[qi];
				weights[i] += weightFunction(point, otherPoint, d2, d_max, densities[i]);
			}
		}

		// Build a heap for the samples using their weights
		MaxHeap<int> heap = new MaxHeap<int>(inputPoints.Length);
		for (int i = 0; i < inputPoints.Length; i++)
			heap.PushObj(i, weights[i]);

		// While the number of samples is greater than desired
		int sampleCount = inputPoints.Length;
		while (sampleCount > outputPoints.Length)
		{
			// Pull the top sample from heap
			var elim = heap.PopObj();
			var pElim = inputPoints[elim];
			// For each sample around it, remove its weight contribution and update the heap
			foreach (var (qi, d2) in grid.Radius(pElim))
			{
				var point = inputPoints[qi];
				weights[qi] -= weightFunction(point, pElim, d2, d_max, densities[qi]);
				heap.SetValue(qi, weights[qi]);
			}
			sampleCount--;
		}

		var outputIndex = 0;
		foreach (var i in heap.FlushResult())
		{
			outputPoints[outputIndex++] = inputPoints[i];
		}
	}

	private sealed class Grid2D
	{
		private readonly float2[] _points;
		private readonly double _cellSize;
		private readonly float _dmax2;
		private readonly Dictionary<long, int> _heads;
		private readonly int[] _next;

		public Grid2D(float2[] points, float dMax)
		{
			_points = points;
			_cellSize = dMax * (1.0 + 1e-5);
			_dmax2 = dMax * dMax;
			_heads = new Dictionary<long, int>(points.Length);
			_next = new int[points.Length];
			for (int i = 0; i < points.Length; i++)
			{
				long key = CellKey(Cell(points[i].x), Cell(points[i].y));
				_next[i] = _heads.TryGetValue(key, out int head) ? head : -1;
				_heads[key] = i;
			}
		}

		private int Cell(float coord) => _cellSize > 0.0 ? (int)Math.Floor(coord / _cellSize) : 0;

		private static long CellKey(int cx, int cy) => ((long)cx << 32) | (uint)cy;

		public IEnumerable<(int index, float sqrDistance)> Radius(float2 p)
		{
			int cx = Cell(p.x);
			int cy = Cell(p.y);
			for (int dy = -1; dy <= 1; dy++)
			{
				for (int dx = -1; dx <= 1; dx++)
				{
					if (!_heads.TryGetValue(CellKey(cx + dx, cy + dy), out int i)) continue;
					while (i >= 0)
					{
						float d2 = lengthsq(_points[i] - p);
						if (d2 <= _dmax2) yield return (i, d2);
						i = _next[i];
					}
				}
			}
		}
	}

	// Returns the minimum radius fraction used by the default weight function.
	static float GetWeightLimitFraction( int inputSize, int outputSize, float beta, float gamma )
	{
		float ratio = (float) outputSize / inputSize;
		return ( 1 - pow( ratio, gamma ) ) * beta;
	}
}
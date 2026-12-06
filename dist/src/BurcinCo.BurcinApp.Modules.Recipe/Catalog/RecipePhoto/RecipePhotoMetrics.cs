using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics.Metrics;

namespace BurcinCo.BurcinApp.Modules.Recipe.Catalog.RecipePhoto;

/// <summary>
/// Long-lived meter instruments shared by the <see cref="Api.RecipePhotoApi"/> minimal-API endpoints.
/// </summary>
[SuppressMessage(
	"Performance",
	"CA1812:Avoid uninstantiated internal classes",
	Justification = "Instantiated via dependency injection.")]
internal sealed class RecipePhotoMetrics : IDisposable
{
	private readonly Meter _meter;
	private readonly Counter<long> _downloadServed;

	public RecipePhotoMetrics(IMeterFactory meterFactory)
	{
		ArgumentNullException.ThrowIfNull(meterFactory);
		_meter = meterFactory.Create(Constants.Metrics.MeterName);
		_downloadServed = _meter.CreateCounter<long>(Constants.Metrics.DownloadServed, unit: "{download}");
	}

	public void RecordDownloadServed(long recipeId) =>
		_downloadServed.Add(1, new KeyValuePair<string, object?>(Constants.Tags.RecipeId, recipeId));

	public void Dispose() => _meter.Dispose();
}

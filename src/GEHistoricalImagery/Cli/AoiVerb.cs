using CommandLine;
using LibEsri;
using LibGoogleEarth;
using LibMapCommon;
using LibMapCommon.Geometry;

namespace GEHistoricalImagery.Cli;

internal abstract class AoiVerb : OptionsBase
{
	[Option('z', "zoom", HelpText = "Zoom level [1-23]", MetaValue = "<N>", Required = true)]
	public int ZoomLevel { get; set; }

	[Option("region-file", SetName = "Region-File", HelpText = "Path to a shp, zipped shapefile, kml or kmz region", MetaValue = "<file.kmz>")]
	public string? RegionFile { get; set; }

	[Option("region", SetName = "Region", Separator = '+', HelpText = "A list of geographic coordinates which are the vertices of the polygonal area of interest. Vertex coordinates delimited with a '+'. ", MetaValue = "<Lt0>,<Ln0>+<Lt1>,<Ln1>+...")]
	public IList<string>? RegionCoordinates { get; set; }

	[Option("lower-left", SetName = "Rectangle-Corners", HelpText = "Geographic coordinate of the lower-left (southwest) corner of the rectangular area of interest.", MetaValue = "<LAT>,<LONG>")]
	public Wgs1984? LowerLeft { get; set; }

	[Option("upper-right", SetName = "Rectangle-Corners", HelpText = "Geographic coordinate of the upper-right (northeast) corner of the rectangular area of interest.", MetaValue = "<LAT>,<LONG>")]
	public Wgs1984? UpperRight { get; set; }

	[Option('p', "parallel", HelpText = $"(Default: ALL_CPUS) Number of concurrent downloads", MetaValue = "<N>")]
	public int ConcurrentDownload { get; set; }

	protected GeoRegion<Wgs1984> Region { get; set; } = null!;
	static AoiVerb()
	{
		GdalLib.Register();
	}

	protected override IEnumerable<string> GetValidationErrors()
	{
		if (ConcurrentDownload <= 0)
			ConcurrentDownload = Environment.ProcessorCount;
		ConcurrentDownload = Math.Clamp(ConcurrentDownload, 1, 100);

		if (ZoomLevel > 23)
			yield return $"Zoom level: {ZoomLevel} is too large. Max zoom is 23";
		else if (ZoomLevel < 1)
			yield return $"Zoom level: {ZoomLevel} is too small. Min zoom is 1";


        if (RegionFile != null)
        {
            IReadOnlyList<RegionFileOption>? options = null;
            string? loadError = null;
            try { options = RegionFileLoader.LoadOptions(RegionFile); }
            catch (Exception ex) { loadError = ex.Message; }
            if (loadError is not null)
            {
                yield return loadError;
                yield break;
            }
            var choices = options!.Select(option => new RegionOption(option)).ToArray();
            var selected = choices.Length == 1 || Quiet
                ? choices.FirstOrDefault()?.Option
                : OptionChooser.WaitForOptions(choices)?.Option;
            foreach (var option in options!)
                if (!ReferenceEquals(option, selected)) option.Region.Dispose();
            if (selected is null)
            {
                yield return "No region selected.";
                yield break;
            }
            Region = selected.Region;
        }
		else if (RegionCoordinates?.Count >= 3)
		{
			var converter = new Wgs1984TypeConverter();
			var coords = new Wgs1984[RegionCoordinates.Count];
			for (int i = 0; i < RegionCoordinates.Count; i++)
			{
				if (converter.ConvertFrom(RegionCoordinates[i]) is not Wgs1984 coord)
				{
					yield return $"Invalid coordinate '{RegionCoordinates[i]}'";
					yield break;
				}
				coords[i] = coord;
			}

			Region = GeoRegion<Wgs1984>.Create(coords); 
		}
		else if (LowerLeft is null && UpperRight is null)
			yield return "An area of interest must be specified either with 'region', 'region-file', or the 'lower-left' and 'upper-right' options";
		else if (LowerLeft is null)
			yield return $"Invalid lower-left coordinate.{Environment.NewLine} Location must be in decimal Lat,Long. e.g. 37.58289,-106.52305";
		else if (UpperRight is null)
			yield return $"Invalid upper-right coordinate.{Environment.NewLine} Location must be in decimal Lat,Long. e.g. 37.58289,-106.52305";
		else
		{
			string? errorMessage = null;
			try
			{
				var llX = LowerLeft.Value.Longitude;
				var llY = LowerLeft.Value.Latitude;
				var urX = UpperRight.Value.Longitude;
				var urY = UpperRight.Value.Latitude;
				if (urX < llX)
					urX += 360;

				Region = GeoRegion<Wgs1984>.Create(
					new Wgs1984(llY, llX),
					new Wgs1984(urY, llX),
					new Wgs1984(urY, urX),
					new Wgs1984(llY, urX));
			}
			catch (Exception e)
			{
				errorMessage = $"Invalid rectangle.{Environment.NewLine} {e.Message}";
			}
			if (errorMessage != null)
				yield return errorMessage;
		}

		if (Region is not null)
		{
			TileStats rectStats;
			if (Provider is Provider.Wayback)
			{
				using var webMerc = Region.Transform<WebMercator>();
				rectStats = webMerc.GetRectangularRegionStats<EsriTile>(ZoomLevel);
			}
			else
				rectStats = Region.GetRectangularRegionStats<KeyholeTile>(ZoomLevel);

			if (rectStats.TileCount < 100_000 || Quiet)
				yield break;

			string? result;
			do
			{
				Console.Error.Write("""
				Warning: the specified region and zoom level spans {0} tiles. This could take a very long time and may fail. Recommended to either decrease the zoom level or shrink the area of interest."
				Do you want to continue? (y/N)  
				""", rectStats.TileCount.ToString("N0"));
				result = Console.ReadLine()?.Trim().ToLower();
			}
			while (result is not ("y" or "n" or "" or null));
			if (result != "y")
				yield return "Aborting due to user request";
		}
	}

	protected EsriTile[] GetTiles(GeoRegion<WebMercator> region)
		=> GetTiles<EsriTile, WebMercator>(region);

	protected KeyholeTile[] GetTiles(GeoRegion<Wgs1984> region)
		=> GetTiles<KeyholeTile, Wgs1984>(region);

	private TTile[] GetTiles<TTile, TCoordinate>(GeoRegion<TCoordinate> region)
		where TTile : IGeoTile<TTile, TCoordinate>
		where TCoordinate : IGeoCoordinate<TCoordinate>
	{
		ProgressWriter.Instance.BeginProgress("Finding Tiles Inside Region: ");
		var progress = new Progress<double>(ProgressWriter.Instance.ReportProgress);
		var regionTiles = region.EnumerateTiles<TTile>(ZoomLevel, progress).Distinct().ToArray();
		ProgressWriter.Instance.EndProgress();
		Console.Error.WriteLine("Found {0} tiles inside region.", regionTiles.Length.ToString("N0"));
		return regionTiles;
	}


    private sealed class RegionOption(RegionFileOption option) : IConsoleOption
    {
        public RegionFileOption Option { get; } = option;
        public string DisplayValue => $"{Option.Name} ({Option.AreaSquareMeters:N0} m^2)";
        public bool DrawOption() => true;
    }
}

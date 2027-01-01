namespace Atomic.Desktop.Compositor.Tests;

public class TaskbarWeatherTests
{
    [Fact]
    public void ForecastShowsCurrentTemperatureAndTodaysRange()
    {
        var forecast = TaskbarWeather.ReadForecast("""
            {
              "current":{"temperature_2m":19.4,"weather_code":80,"is_day":1},
              "daily":{"temperature_2m_max":[24.2],"temperature_2m_min":[13.1]}
            }
            """);
        var tile = new WeatherTile(forecast, "");
        Assert.Equal("19°", tile.Temperature);
        Assert.Equal("Showers · Min 13° / Max 24°", tile.Tooltip);
        Assert.Equal(24.2, forecast.High);
        Assert.Equal(13.1, forecast.Low);
    }

    [Theory]
    [InlineData(0, true, "Sun")]
    [InlineData(0, false, "Moon")]
    [InlineData(2, true, "PartlyCloudy")]
    [InlineData(2, false, "PartlyCloudyNight")]
    [InlineData(3, true, "Cloud")]
    [InlineData(45, true, "Fog")]
    [InlineData(80, false, "Rain")]
    [InlineData(85, true, "Snow")]
    [InlineData(95, true, "Storm")]
    public void ConditionsSelectAndRenderAnIcon(int code, bool day, string expected)
    {
        var forecast = new WeatherForecast(20, 12, 25, code, day);
        var glyph = forecast.Condition.Glyph;
        Assert.Equal(expected, glyph.ToString());
        const int pixels = WeatherIcons.Size * 2;
        var rgba = new byte[pixels * pixels * 4];
        WeatherIcons.Draw(rgba, pixels, pixels, pixels * 4, 2, 0, 0, glyph);
        Assert.Contains((byte)255, rgba);
        Assert.Equal(0, rgba[3]);
    }

    [Fact]
    public void WeatherHitTargetStaysWithTheDockAndDoesNotOverlapTheClock()
    {
        const string clock = "Jan 1 17:00\t91";
        var tile = new WeatherTile(new WeatherForecast(20, 12, 25, 0, true), "");
        var layout = Bar.ComputeLayout(640, 480, clock, [], weather: tile).SlideDown(4);
        var box = layout.Weather!.Value.Bounds;
        Assert.Equal(layout.Clock.X, box.X + box.W);
        Assert.Equal(layout.Clock.Y, box.Y);
        Assert.Equal(box, layout.HoverBounds((box.X, box.Y)));
        Assert.Equal((box, "Sunny · Min 12° / Max 25°"), layout.HoveredIcon((box.X, box.Y)));
        Assert.Equal("https://www.bom.gov.au/location/australia/australian-capital-territory/australian-capital-territory/bnsw_pt027-canberra", layout.WeatherLinkAt(box.X, box.Y));
        Assert.Null(layout.WeatherLinkAt(layout.Clock.X, layout.Clock.Y));
        Assert.Null(Bar.ComputeLayout(100, 480, clock, [], weather: tile).Weather);
    }

    [Fact]
    public async Task RefreshKeepsLastForecastAndRetriesAfterFailure()
    {
        var forecast = new WeatherForecast(20, 12, 25, 0, true);
        var clock = new TestClock();
        var calls = 0;
        var redraws = 0;
        var weather = new TaskbarWeather(() => ++calls == 2
            ? Task.FromException<WeatherForecast>(new HttpRequestException())
            : Task.FromResult(forecast), clock) { Dirty = () => redraws++ };

        Assert.Equal("—", weather.Tile.Temperature);
        await weather.RefreshAsync();
        await weather.RefreshAsync();
        Assert.Equal(1, calls);
        Assert.Equal(1, redraws);
        Assert.Equal(forecast, weather.Tile.Forecast);

        clock.Now += TimeSpan.FromMinutes(15);
        await weather.RefreshAsync();
        Assert.Equal("Last available · Min 12° / Max 25°", weather.Tile.Tooltip);
        Assert.Equal(forecast, weather.Tile.Forecast);
        await weather.RefreshAsync();
        Assert.Equal(2, calls);

        clock.Now += TimeSpan.FromMinutes(2);
        await weather.RefreshAsync();
        Assert.Equal(3, redraws);
        Assert.Equal("Sunny · Min 12° / Max 25°", weather.Tile.Tooltip);
    }

    private sealed class TestClock : TimeProvider
    {
        internal DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }
}

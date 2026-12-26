using Squid.Api.LiveEvents;
using Squid.Api.LiveEvents.Exceptions;
using Squid.Core.Settings.LiveEvents;

namespace Squid.UnitTests.LiveEvents;

public class LiveStreamPlacesTests
{
    private readonly LiveStreamPlaces _places = new(new LiveEventSetting { StreamsPerPerson = 2 });

    [Fact]
    public void OnePerson_HasSoManyPlaces_AndAnotherHasTheirOwn()
    {
        _places.Take(1);
        _places.Take(1);

        Should.Throw<LiveStreamLimitReachedException>(() => _places.Take(1)).Message.ShouldContain("2");
        _places.Take(2);
    }

    [Fact]
    public void APlaceGivenBack_CanBeTakenAgain_Once()
    {
        var place = _places.Take(1);
        _places.Take(1);

        place.Dispose();
        place.Dispose();

        _places.Take(1);
        Should.Throw<LiveStreamLimitReachedException>(() => _places.Take(1));
    }
}

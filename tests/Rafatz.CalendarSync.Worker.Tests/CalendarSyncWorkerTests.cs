using AutoFixture;
using AutoFixture.AutoMoq;
using CalDAV.Models;
using Microsoft.Extensions.Options;
using Moq;

namespace Rafatz.CalendarSync.Worker.Tests;

public class CalendarSyncWorkerTests
{
    private readonly IFixture _fixture = new Fixture().Customize(new AutoMoqCustomization());
    private readonly Mock<ISourceCalDavClient> _sourceCalDavMock;
    private readonly Mock<ITargetCalDavClient> _targetCalDavMock;
    private readonly Mock<IOptions<CalendarSyncSettings>> _optionsMock;
    private readonly CalendarSyncSettings _settings;
    private readonly CalendarSyncWorker _sut;

    public CalendarSyncWorkerTests()
    {
        _sourceCalDavMock = _fixture.Freeze<Mock<ISourceCalDavClient>>();
        _targetCalDavMock = _fixture.Freeze<Mock<ITargetCalDavClient>>();
        _optionsMock = _fixture.Freeze<Mock<IOptions<CalendarSyncSettings>>>();

        _settings = _fixture.Build<CalendarSyncSettings>()
            .With(x => x.SourceServerUrl, new Uri("https://source.com/"))
            .With(x => x.SourceCalendarUrl, new Uri("https://source.com/cal/"))
            .With(x => x.TargetServerUrl, new Uri("https://target.com/"))
            .With(x => x.TargetCalendarUrl, new Uri("https://target.com/cal/"))
            .With(x => x.SourceEventPattern, "SYNC")
            .With(x => x.TargetEventName, "Merged Event")
            .With(x => x.SyncDaysAhead, 1)
            .With(x => x.PrependMinutes, 0)
            .With(x => x.SyncIntervalMinutes, 60)
            .With(x => x.OnlySyncBusyEvents, true)
            .Create();

        _optionsMock.Setup(x => x.Value).Returns(_settings);

        _sut = _fixture.Create<CalendarSyncWorker>();
    }

    [Fact]
    public async Task RunSyncAsync_WhenMatchingEventsFound_CreatesTargetEvent()
    {
        // Arrange
        var today = DateTime.UtcNow.Date;
        var cancellationToken = CancellationToken.None;

        var sourceEvents = new List<CalendarEvent>
        {
            BuildSourceEvent("SYNC: Meeting", today.AddHours(10), today.AddHours(11), "BUSY"),
            BuildSourceEvent("SYNC: Call", today.AddHours(14), today.AddHours(15), "BUSY")
        };

        SetupSourceEvents(sourceEvents);
        SetupTargetEvents(new List<CalendarEvent>());
        SetupPastTargetEvents(new List<CalendarEvent>(), today);

        // Act
        await CallRunSyncAsync(cancellationToken);

        // Assert
        _targetCalDavMock.Verify(x => x.CreateEventAsync(
            _settings.TargetEventName,
            today.AddHours(10),
            today.AddHours(15),
            cancellationToken), Times.Once);
    }

    [Fact]
    public async Task RunSyncAsync_WhenNoMatchingEventsFound_DeletesExistingTargetEvent()
    {
        // Arrange
        var today = DateTime.UtcNow.Date;
        var cancellationToken = CancellationToken.None;

        var sourceEvents = new List<CalendarEvent>
        {
            BuildSourceEvent("Other: Meeting", today.AddHours(10), today.AddHours(11), "BUSY")
        };

        var targetEvents = new List<CalendarEvent>
        {
            _fixture.Build<CalendarEvent>()
                .With(x => x.Summary, _settings.TargetEventName)
                .With(x => x.Href, "/event1")
                .With(x => x.ETag, "tag1")
                .With(x => x.StartTime, today.AddHours(10))
                .With(x => x.EndTime, today.AddHours(11))
                .Create()
        };

        SetupSourceEvents(sourceEvents);
        SetupTargetEvents(targetEvents);
        SetupPastTargetEvents(new List<CalendarEvent>(), today);

        // Act
        await CallRunSyncAsync(cancellationToken);

        // Assert
        _targetCalDavMock.Verify(x => x.DeleteEventAsync("/event1", "tag1", cancellationToken), Times.Once);
    }

    [Fact]
    public async Task RunSyncAsync_WhenStaleEventExists_DeletesStaleAndCreatesNew()
    {
        // Arrange
        var today = DateTime.UtcNow.Date;
        var cancellationToken = CancellationToken.None;

        var sourceEvents = new List<CalendarEvent>
        {
            BuildSourceEvent("SYNC: Meeting", today.AddHours(10), today.AddHours(12), "BUSY")
        };

        // Stale because of different time
        var targetEvents = new List<CalendarEvent>
        {
            _fixture.Build<CalendarEvent>()
                .With(x => x.Summary, _settings.TargetEventName)
                .With(x => x.Href, "/stale")
                .With(x => x.ETag, "tag")
                .With(x => x.StartTime, today.AddHours(10))
                .With(x => x.EndTime, today.AddHours(11))
                .Create()
        };

        SetupSourceEvents(sourceEvents);
        SetupTargetEvents(targetEvents);
        SetupPastTargetEvents(new List<CalendarEvent>(), today);

        // Act
        await CallRunSyncAsync(cancellationToken);

        // Assert
        _targetCalDavMock.Verify(x => x.DeleteEventAsync("/stale", "tag", cancellationToken), Times.Once);
        _targetCalDavMock.Verify(x => x.CreateEventAsync(
            _settings.TargetEventName,
            today.AddHours(10),
            today.AddHours(12),
            cancellationToken), Times.Once);
    }

    [Fact]
    public async Task RunSyncAsync_WhenMatchingEventsIncludeTentativeAndFree_IgnoresNonBusyEvents()
    {
        // Arrange
        var today = DateTime.UtcNow.Date;
        var cancellationToken = CancellationToken.None;

        var sourceEvents = new List<CalendarEvent>
        {
            BuildSourceEvent("SYNC: Tentative", today.AddHours(8), today.AddHours(9), "TENTATIVE"),
            BuildSourceEvent("SYNC: Confirmed", today.AddHours(10), today.AddHours(11), " busy "),
            BuildSourceEvent("SYNC: Free", today.AddHours(16), today.AddHours(17), "FREE")
        };

        SetupSourceEvents(sourceEvents);
        SetupTargetEvents(new List<CalendarEvent>());
        SetupPastTargetEvents(new List<CalendarEvent>(), today);

        // Act
        await CallRunSyncAsync(cancellationToken);

        // Assert
        _targetCalDavMock.Verify(x => x.CreateEventAsync(
            _settings.TargetEventName,
            today.AddHours(10),
            today.AddHours(11),
            cancellationToken), Times.Once);
    }

    [Fact]
    public async Task RunSyncAsync_WhenOnlyTentativeEventExistsAndTargetExists_DeletesExistingTargetEvent()
    {
        // Arrange
        var today = DateTime.UtcNow.Date;
        var cancellationToken = CancellationToken.None;

        var sourceEvents = new List<CalendarEvent>
        {
            BuildSourceEvent("SYNC: Tentative", today.AddHours(10), today.AddHours(11), "TENTATIVE")
        };

        var targetEvents = new List<CalendarEvent>
        {
            _fixture.Build<CalendarEvent>()
                .With(x => x.Summary, _settings.TargetEventName)
                .With(x => x.Href, "/event1")
                .With(x => x.ETag, "tag1")
                .With(x => x.StartTime, today.AddHours(10))
                .With(x => x.EndTime, today.AddHours(11))
                .Create()
        };

        SetupSourceEvents(sourceEvents);
        SetupTargetEvents(targetEvents);
        SetupPastTargetEvents(new List<CalendarEvent>(), today);

        // Act
        await CallRunSyncAsync(cancellationToken);

        // Assert
        _targetCalDavMock.Verify(x => x.DeleteEventAsync("/event1", "tag1", cancellationToken), Times.Once);
        _targetCalDavMock.Verify(x => x.CreateEventAsync(
            It.IsAny<string>(),
            It.IsAny<DateTime>(),
            It.IsAny<DateTime>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RunSyncAsync_WhenBusyStatusMissingOrICalendarDataInvalid_IgnoresThoseEvents()
    {
        // Arrange
        var today = DateTime.UtcNow.Date;
        var cancellationToken = CancellationToken.None;

        var sourceEvents = new List<CalendarEvent>
        {
            BuildSourceEvent("SYNC: Missing Status", today.AddHours(8), today.AddHours(9), busyStatus: null),
            BuildSourceEventWithRawIcal("SYNC: Empty iCal", today.AddHours(9), today.AddHours(10), string.Empty),
            BuildSourceEventWithRawIcal("SYNC: Invalid iCal", today.AddHours(14), today.AddHours(15), "not-valid-ical"),
            BuildSourceEvent("SYNC: Valid Busy", today.AddHours(12), today.AddHours(13), "BUSY")
        };

        SetupSourceEvents(sourceEvents);
        SetupTargetEvents(new List<CalendarEvent>());
        SetupPastTargetEvents(new List<CalendarEvent>(), today);

        // Act
        await CallRunSyncAsync(cancellationToken);

        // Assert
        _targetCalDavMock.Verify(x => x.CreateEventAsync(
            _settings.TargetEventName,
            today.AddHours(12),
            today.AddHours(13),
            cancellationToken), Times.Once);
    }

    [Fact]
    public async Task RunSyncAsync_WhenOnlySyncBusyEventsIsFalse_IncludesNonBusyAndMissingStatusEvents()
    {
        // Arrange
        var today = DateTime.UtcNow.Date;
        var cancellationToken = CancellationToken.None;

        var settings = new CalendarSyncSettings
        {
            SourceServerUrl = _settings.SourceServerUrl,
            SourceCalendarUrl = _settings.SourceCalendarUrl,
            SourceUsername = _settings.SourceUsername,
            SourcePassword = _settings.SourcePassword,
            TargetServerUrl = _settings.TargetServerUrl,
            TargetCalendarUrl = _settings.TargetCalendarUrl,
            TargetUsername = _settings.TargetUsername,
            TargetPassword = _settings.TargetPassword,
            SourceEventPattern = _settings.SourceEventPattern,
            TargetEventName = _settings.TargetEventName,
            SyncDaysAhead = _settings.SyncDaysAhead,
            PrependMinutes = _settings.PrependMinutes,
            SyncIntervalMinutes = _settings.SyncIntervalMinutes,
            OnlySyncBusyEvents = false
        };
        _optionsMock.Setup(x => x.Value).Returns(settings);
        var worker = _fixture.Create<CalendarSyncWorker>();

        var sourceEvents = new List<CalendarEvent>
        {
            BuildSourceEvent("SYNC: Tentative", today.AddHours(9), today.AddHours(10), "TENTATIVE"),
            BuildSourceEvent("SYNC: Missing Status", today.AddHours(13), today.AddHours(14), busyStatus: null)
        };

        SetupSourceEvents(sourceEvents);
        SetupTargetEvents(new List<CalendarEvent>());
        SetupPastTargetEvents(new List<CalendarEvent>(), today);

        // Act
        await CallRunSyncAsync(worker, cancellationToken);

        // Assert
        _targetCalDavMock.Verify(x => x.CreateEventAsync(
            settings.TargetEventName,
            today.AddHours(9),
            today.AddHours(14),
            cancellationToken), Times.Once);
    }

    private CalendarEvent BuildSourceEvent(string summary, DateTime startTime, DateTime endTime, string? busyStatus)
    {
        var busyStatusLine = busyStatus is null
            ? string.Empty
            : $"X-MICROSOFT-CDO-BUSYSTATUS:{busyStatus}\r\n";

        var ical =
            $"BEGIN:VCALENDAR\r\n" +
            $"VERSION:2.0\r\n" +
            $"PRODID:-//Rafatz//CalendarSyncTests//EN\r\n" +
            $"BEGIN:VEVENT\r\n" +
            $"UID:{Guid.NewGuid()}\r\n" +
            $"SUMMARY:{summary}\r\n" +
            $"DTSTART:{startTime:yyyyMMdd'T'HHmmss'Z'}\r\n" +
            $"DTEND:{endTime:yyyyMMdd'T'HHmmss'Z'}\r\n" +
            $"{busyStatusLine}" +
            $"END:VEVENT\r\n" +
            $"END:VCALENDAR\r\n";

        return BuildSourceEventWithRawIcal(summary, startTime, endTime, ical);
    }

    private CalendarEvent BuildSourceEventWithRawIcal(string summary, DateTime startTime, DateTime endTime, string ical)
    {
        return _fixture.Build<CalendarEvent>()
            .With(x => x.Summary, summary)
            .With(x => x.StartTime, startTime)
            .With(x => x.EndTime, endTime)
            .With(x => x.ICalendarData, ical)
            .Create();
    }

    private Task CallRunSyncAsync(CancellationToken cancellationToken) =>
        CallRunSyncAsync(_sut, cancellationToken);

    private static async Task CallRunSyncAsync(CalendarSyncWorker worker, CancellationToken cancellationToken)
    {
        var runSyncAsync = typeof(CalendarSyncWorker).GetMethod("RunSyncAsync", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        await (Task)runSyncAsync!.Invoke(worker, [cancellationToken])!;
    }

    private void SetupSourceEvents(IReadOnlyList<CalendarEvent> events)
    {
        _sourceCalDavMock.Setup(x => x.GetEventsAsync(
                It.IsAny<DateTime>(),
                It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(events);
    }

    private void SetupTargetEvents(IReadOnlyList<CalendarEvent> events)
    {
        _targetCalDavMock.Setup(x => x.GetEventsAsync(
                It.IsAny<DateTime>(),
                It.IsAny<DateTime>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(events);
    }

    private void SetupPastTargetEvents(IReadOnlyList<CalendarEvent> events, DateTime today)
    {
        _targetCalDavMock.Setup(x => x.GetEventsAsync(
                It.Is<DateTime>(d => d < today),
                It.Is<DateTime>(d => d.Date == today.Date),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(events);
    }
}
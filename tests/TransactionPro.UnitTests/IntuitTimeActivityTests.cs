using System.Text.Json;
using Intuit.Ipp.Data;
using Intuit.Ipp.Utility;
using TransactionPro.Application;
using TransactionPro.Infrastructure;

namespace TransactionPro.UnitTests;

public sealed class IntuitTimeActivityTests
{
    [Fact]
    public void ExportUsesElapsedTimeLessBreakWhenQuickBooksOmitsExplicitDuration()
    {
        var activity = new TimeActivity
        {
            StartTime = new DateTime(2026, 12, 14, 9, 0, 0),
            StartTimeSpecified = true,
            EndTime = new DateTime(2026, 12, 14, 12, 15, 0),
            EndTimeSpecified = true,
            BreakMinutes = 30,
            BreakMinutesSpecified = true
        };
        var row = IntuitExportGateway.TimeActivityRow(activity);
        Assert.Equal("2", row["Hours"]);
        Assert.Equal("45", row["Minutes"]);

        activity.Hours = 2;
        activity.HoursSpecified = true;
        row = IntuitExportGateway.TimeActivityRow(activity);
        Assert.Equal("2", row["Hours"]);
        Assert.Equal("0", row["Minutes"]);
    }

    [Theory]
    [InlineData(TimeWorkerType.Employee, 0, 30)]
    [InlineData(TimeWorkerType.Vendor, 2, 0)]
    public void BuildsConfirmsAndExportsTimeActivity(TimeWorkerType worker, int hours, int minutes)
    {
        var activity = new PreparedTimeActivity("TIME-1", worker, "7", new(2026, 12, 14), hours, minutes, "Site visit", [2], []);
        var payload = IntuitQboGateway.BuildTimeActivity(activity);
        var serializer = new JsonObjectSerializer();
        using var json = JsonDocument.Parse(serializer.Serialize(payload));
        Assert.Equal(worker.ToString(), json.RootElement.GetProperty("NameOf").GetString());
        var workerRef = worker == TimeWorkerType.Employee ? "EmployeeRef" : "VendorRef";
        Assert.Equal("7", json.RootElement.GetProperty(workerRef).GetProperty("value").GetString());
        Assert.False(json.RootElement.TryGetProperty(worker == TimeWorkerType.Employee ? "VendorRef" : "EmployeeRef", out _));
        Assert.Equal(hours, json.RootElement.GetProperty("Hours").GetInt32());
        Assert.Equal(minutes, json.RootElement.GetProperty("Minutes").GetInt32());
        Assert.Equal("NotBillable", json.RootElement.GetProperty("BillableStatus").GetString());
        Assert.False(json.RootElement.TryGetProperty("DocNumber", out _));

        payload.Id = "31";
        var response = serializer.Serialize(payload);
        payload = Assert.IsType<TimeActivity>(serializer.Deserialize<TimeActivity>(response));
        Assert.True(IntuitQboGateway.MatchesTimeActivity(payload, activity));
        var export = IntuitExportGateway.TimeActivityRow(payload);
        Assert.Equal("31", export["Id"]);
        Assert.Equal("2026-12-14", export["TxnDate"]);
        Assert.Equal(worker.ToString(), export["NameOf"]);
        Assert.Equal("7", export["WorkerId"]);
        Assert.Equal("Site visit", export["Description"]);
        Assert.Equal(hours.ToString(), export["Hours"]);
        Assert.Equal(minutes.ToString(), export["Minutes"]);

        payload.HoursSpecified = hours != 0;
        payload.MinutesSpecified = minutes != 0;
        Assert.True(IntuitQboGateway.MatchesTimeActivity(payload, activity));
        payload.BillableStatus = BillableStatusEnum.Billable;
        Assert.False(IntuitQboGateway.MatchesTimeActivity(payload, activity));
        payload.BillableStatus = BillableStatusEnum.NotBillable;
        payload.TxnDate = payload.TxnDate.AddDays(1);
        Assert.False(IntuitQboGateway.MatchesTimeActivity(payload, activity));
        payload.TxnDate = payload.TxnDate.AddDays(-1);
        payload.MinutesSpecified = true;
        payload.Minutes = minutes + 1;
        Assert.False(IntuitQboGateway.MatchesTimeActivity(payload, activity));

    }
}

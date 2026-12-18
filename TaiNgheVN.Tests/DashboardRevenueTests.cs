using TaiNgheVN.Core.Entities;
using TaiNgheVN.Web.Areas.Admin.Controllers;

namespace TaiNgheVN.Tests;

public class DashboardRevenueTests
{
    [Fact]
    public void BuildRevenueSeries_Returns30Days_For30dRange()
    {
        var today = new DateTime(2026, 12, 16);
        var orders = new[]
        {
            new Order { Status = OrderStatus.Delivered, OrderDate = new DateTime(2026, 12, 16, 2, 0, 0, DateTimeKind.Utc), DiscountedTotal = 1_500_000 },
            new Order { Status = OrderStatus.Delivered, OrderDate = new DateTime(2026, 12, 10, 10, 0, 0, DateTimeKind.Utc), DiscountedTotal = 500_000 },
            new Order { Status = OrderStatus.Delivered, OrderDate = new DateTime(2026, 10, 1, 10, 0, 0, DateTimeKind.Utc), DiscountedTotal = 9_999_000 }
        };

        var series = DashboardController.BuildRevenueSeries(orders, today, "30d");

        Assert.Equal(30, series.Count);
        Assert.Equal("17/11", series.First().Date);
        Assert.Equal("16/12", series.Last().Date);
        Assert.Equal(2_000_000, series.Sum(x => x.Amount));
        Assert.Equal(2, series.Sum(x => x.OrderCount));
    }

    [Fact]
    public void BuildRevenueSeries_Returns90Days_For90dRange()
    {
        var today = new DateTime(2026, 12, 16);
        var orders = new[]
        {
            new Order { Status = OrderStatus.Delivered, OrderDate = new DateTime(2026, 11, 10, 10, 0, 0, DateTimeKind.Utc), DiscountedTotal = 3_200_000 }
        };

        var series = DashboardController.BuildRevenueSeries(orders, today, "90d");

        Assert.Equal(90, series.Count);
        Assert.Equal(3_200_000, series.Sum(x => x.Amount));
        Assert.Equal(1, series.Sum(x => x.OrderCount));
    }

    [Fact]
    public void BuildRevenueSeries_Returns12Months_For12mRange()
    {
        var today = new DateTime(2026, 12, 16);
        var orders = new[]
        {
            new Order { Status = OrderStatus.Delivered, OrderDate = new DateTime(2026, 2, 15, 10, 0, 0, DateTimeKind.Utc), DiscountedTotal = 4_000_000 },
            new Order { Status = OrderStatus.Delivered, OrderDate = new DateTime(2026, 11, 10, 10, 0, 0, DateTimeKind.Utc), DiscountedTotal = 2_500_000 }
        };

        var series = DashboardController.BuildRevenueSeries(orders, today, "12m");

        Assert.Equal(12, series.Count);
        Assert.Equal("01/2026", series.First().Date);
        Assert.Equal("12/2026", series.Last().Date);
        Assert.Equal(6_500_000, series.Sum(x => x.Amount));
        Assert.Equal(2, series.Sum(x => x.OrderCount));
    }

    [Fact]
    public void BuildRevenueSeries_BucketsByVietnamBusinessDate_NotUtcDate()
    {
        // 2026-12-17 18:30 UTC = 2026-12-18 01:30 in Vietnam (UTC+7).
        var todayVn = new DateTime(2026, 12, 18);
        var orderUtc = new DateTime(2026, 12, 17, 18, 30, 0, DateTimeKind.Utc);

        var orders = new[]
        {
            new Order { Status = OrderStatus.Delivered, OrderDate = orderUtc, DiscountedTotal = 750_000 }
        };

        var series = DashboardController.BuildRevenueSeries(orders, todayVn, "30d");

        Assert.Equal("18/12", series.Last().Date);
        Assert.Equal(750_000, series.Last().Amount);
        Assert.Equal(1, series.Last().OrderCount);
        Assert.Equal(0, series.Single(p => p.Date == "17/12").Amount);
    }

    [Fact]
    public void BuildRevenueSeries_EmptyOrders_ReturnsZeroFilledSeries()
    {
        var series = DashboardController.BuildRevenueSeries(Array.Empty<Order>(), new DateTime(2026, 12, 16), "invalid");

        Assert.Equal(30, series.Count);
        Assert.All(series, p =>
        {
            Assert.Equal(0, p.Amount);
            Assert.Equal(0, p.OrderCount);
        });
    }
}

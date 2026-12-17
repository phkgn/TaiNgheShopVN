using TaiNgheVN.Core.Models;
using Xunit;

namespace TaiNgheVN.Tests;

public class VietQrOptionsTests
{
    [Fact]
    public void VietQrOptions_IsConfigured_FalseWhenAccountMissing()
    {
        var opts = new VietQrOptions();
        Assert.False(opts.IsConfigured);

        opts.AccountNo = "0338261851";
        Assert.False(opts.IsConfigured);

        opts.AccountName = "Phan Gia Khang";
        Assert.True(opts.IsConfigured);
    }

    [Fact]
    public void VietQrOptions_BuildsValidImgVietQrUrl()
    {
        var opts = new VietQrOptions
        {
            BankId = "MB",
            BankName = "MBBank",
            AccountNo = "0338261851",
            AccountName = "Phan Gia Khang",
            Template = "compact2",
            TransferPrefix = "TAINGHEVN"
        };

        Assert.Equal("TAINGHEVN 145", opts.BuildTransferContent(145));

        var url = opts.BuildQrImageUrl(145, 2_515_000);
        Assert.Equal(
            "https://img.vietqr.io/image/MB-0338261851-compact2.png?amount=2515000&addInfo=TAINGHEVN%20145&accountName=PHAN%20GIA%20KHANG",
            url);
    }
}

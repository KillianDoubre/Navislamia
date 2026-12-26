using Microsoft.EntityFrameworkCore;
using System.Text.RegularExpressions;

namespace Navislamia.E2ETests.Scenarios;

/// <summary>The item shop, through its real web page, and its storage.</summary>
public sealed class ShopTests : Scenario
{
    [Test]
    public async Task An_article_is_bought_on_the_page_and_taken_from_the_storage()
    {
        var player = await EnterAsync(new Setup { Admin = true });
        await player.CommandAsync("/addcash 1000");
        player.Mark();
        player.Say("/cshop");
        var open = await player.ExpectAsync(10001, what: "the shop's password");
        // client_id, account_id, one_time_password: what the client folds into its URL.
        using var http = new HttpClient();
        var url = $"http://127.0.0.1:{GameWorld.ShopPort}/login.aspx?server=x&id={EncodeId(open)}";
        var page = await http.GetStringAsync(url);
        page.Should().MatchRegex("1[ ,.\u00a0]?000", "the balance");
        (await http.GetAsync(url)).IsSuccessStatusCode.Should().BeFalse("the password works once");

        var form = Regex.Match(page, "<form.*?</form>", RegexOptions.Singleline).Value;
        var fields = Regex.Matches(form, "<input[^>]*name=\"([^\"]+)\"[^>]*value=\"([^\"]*)\"").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        var action = Regex.Match(form, "action=\"([^\"]+)\"").Groups[1].Value;
        player.Mark();
        var bought = await http.PostAsync($"http://127.0.0.1:{GameWorld.ShopPort}{action}", new FormUrlEncodedContent(fields));
        bought.IsSuccessStatusCode.Should().BeTrue();
        (await player.ExpectAsync(10003, what: "the counters")).U16(7).Should().BeGreaterThan(0);

        player.Mark();
        player.Say("/cstorage");
        var storage = await player.ExpectAsync(10004, f => f.U16(7) > 0, what: "the storage");
        var (uid, code, count) = (storage.U32(9), storage.I32(13), storage.U16(17));
        var held = player.CountOf(code);
        (await player.AskAsync(10005, uid, count)).Should().Be(ResultCode.Success);
        await player.UntilAsync(() => player.CountOf(code) == held + count, "the article in the bag");
        await player.SettleAsync();
        (await player.AskAsync(10005, uid, count)).Should().Be(ResultCode.AccessDenied, "taken once");
    }

    [Test]
    public async Task Points_spent_in_a_burst_of_orders_buy_what_they_can_pay()
    {
        var player = await EnterAsync(new Setup { Admin = true });
        player.Mark();
        player.Say("/cshop");
        using var http = new HttpClient();
        var root = $"http://127.0.0.1:{GameWorld.ShopPort}";
        var open = await player.ExpectAsync(10001, what: "the shop's password");
        var account = (long)open.I32(11);
        var page = await http.GetStringAsync($"{root}/login.aspx?server=x&id={EncodeId(open)}");
        var form = Regex.Match(page, "<form.*?</form>", RegexOptions.Singleline).Value;
        var fields = Regex.Matches(form, "<input[^>]*name=\"([^\"]+)\"[^>]*value=\"([^\"]*)\"").ToDictionary(m => m.Groups[1].Value, m => m.Groups[2].Value);
        var action = Regex.Match(form, "action=\"([^\"]+)\"").Groups[1].Value;
        using var catalog = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(GameWorld.Repository(), "DevConsole", "item-shop.73.json")));
        var price = catalog.RootElement.GetProperty("ItemShop").GetProperty("Entries").EnumerateArray()
            .First(e => e.GetProperty("Id").GetInt32() == int.Parse(fields["id"])).GetProperty("Price").GetInt32();
        Task Order() => http.PostAsync(root + action, new FormUrlEncodedContent(fields));

        await Order();
        await player.CommandAsync($"/addcash {price * 2 + price - 1}");
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Order()));

        await using var db = GameWorld.Telecaster();
        (await db.PaidItems.CountAsync(p => p.AccountId == account)).Should().Be(2, "the first order had no point, the burst had two articles' worth");
        (await db.AccountCashPoints.SingleAsync(p => p.AccountId == account)).Points.Should().Be(price - 1);
    }

    /// <summary>The request of the shop's own button, answered like the chat command; each opening has its own password.</summary>
    [Test]
    public async Task The_shop_opens_by_its_button_too()
    {
        var player = await EnterAsync();
        player.Send(10000);
        var first = await player.ExpectAsync(10001, what: "the password");
        player.Mark();
        player.Send(10000);
        var second = await player.ExpectAsync(10001, what: "another password");

        second.I32(11).Should().Be(first.I32(11), "the same account");
        second.I32(15).Should().NotBe(first.I32(15));
        using var http = new HttpClient();
        (await http.GetAsync($"http://127.0.0.1:{GameWorld.ShopPort}/login.aspx?server=x&id=0000")).IsSuccessStatusCode.Should().BeFalse("a made-up address");
    }

    /// <summary>The <c>id</c> of the shop's URL, folded as the client does it (Gala Lab's ItemShopUrlEncoder).</summary>
    private static string EncodeId(byte[] open)
    {
        var id = Navislamia.Game.Services.ItemShop.ItemShopRules.EncodeId(0x16ee69e8, open.I32(15), open.I32(7), open.I32(11));
        return id;
    }
}

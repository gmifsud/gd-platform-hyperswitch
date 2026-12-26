using System.Text.Json;
using Hyperswitch.Api;
using Hyperswitch.Application;

namespace Hyperswitch.Tests;

public class RequestTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 26, 0, 0, 0, TimeSpan.Zero);

    [Theory]
    [InlineData("""{"amount":100,"currency":"USD","setup_future_usage":"off_session"}""", "setup_future_usage")]
    [InlineData("""{"amount":100,"currency":"USD","authentication_type":"three_ds"}""", "three_ds")]
    [InlineData("""{"amount":100,"currency":"USD","capture_method":"manual_multiple"}""", "manual_multiple")]
    [InlineData("""{"amount":100,"currency":"USD","payment_method":"wallet"}""", "wallet")]
    [InlineData("""{"amount":100,"currency":"USD","payment_method_data":{"wallet":{}}}""", "payment_method_data.wallet")]
    [InlineData("""{"amount":0,"currency":"USD"}""", "zero")]
    public void Anything_outside_the_slice_is_refused(string json, string named)
    {
        var error = Assert.Throws<ApiException>(() => Parse(json));
        Assert.Equal(501, error.Status);
        Assert.Contains(named, error.Message);
    }

    [Fact]
    public void Unported_fields_that_are_null_are_accepted() => Assert.Equal(100, Parse("""{"amount":100,"currency":"USD","customer_id":null}""").Amount);

    [Theory]
    [InlineData("4242424242424242", "12", "2026", "123", null)]
    [InlineData("4242 4242 4242 4242", "12", "26", "1234", null)]
    [InlineData("4242424242424241", "12", "2030", "123", "Json deserialize error: card number invalid")]
    [InlineData("4242424242424242", "11", "2026", "123", "Card Expired")]
    [InlineData("4242424242424242", "13", "2030", "123", "Invalid Expiry Month")]
    [InlineData("4242424242424242", "12", "2020", "123", "Invalid Expiry Year")]
    [InlineData("4242424242424242", "12", "2030", "12", "Invalid card_cvc length")]
    public void Card_checks(string number, string month, string year, string cvc, string? expected)
    {
        var body = new CardBody { CardNumber = number, CardExpMonth = month, CardExpYear = year, CardCvc = cvc };
        Assert.Equal(expected, Record.Exception(() => body.ToCard(Now))?.Message);
    }

    [Fact]
    public void A_card_never_prints_its_number() =>
        Assert.DoesNotContain("4242", new CardBody { CardNumber = "4242424242424242", CardExpMonth = "12", CardExpYear = "2030", CardCvc = "123" }.ToCard(Now).ToString());

    private static CreatePayment Parse(string json) => JsonSerializer.Deserialize(json, RequestJson.Default.CreatePaymentBody)!.ToCommand(Now);
}

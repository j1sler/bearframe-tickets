using TicketWeave.Server.Domain;
using TicketWeave.Server.Infrastructure;

namespace TicketWeave.UnitTests;

public sealed class EntraOptionsTests
{
    private static EntraOptions Good() => new() { TenantId = "11111111-1111-1111-1111-111111111111", ClientId = "22222222-2222-2222-2222-222222222222", OnPremisesDomain = "S-1-5-21-1-2-3" };

    [Fact]
    public void It_is_off_until_a_tenant_is_named_and_then_belongs_to_that_tenant_only()
    {
        new EntraOptions().Validate();
        Assert.Equal(MicrosoftSignIn.Off, new EntraOptions().Mode);
        var options = Good();
        options.Validate();
        Assert.Equal((MicrosoftSignIn.On, "https://login.microsoftonline.com/11111111-1111-1111-1111-111111111111/v2.0"), (options.Mode, options.Authority));
        // These would let in people from every organization.
        foreach (var tenant in new[] { "common", "organizations", "consumers", "lab.example", "{11111111-1111-1111-1111-111111111111}", "../common" })
        {
            options.TenantId = tenant;
            Assert.Throws<InvalidOperationException>(options.Validate);
        }
    }

    [Theory]
    [InlineData("http://signin.lab.example:7475/v2.0", true)]
    [InlineData("http://127.0.0.1:5000/v2.0", true)]
    [InlineData("https://login.microsoftonline.com/common/v2.0", false)]
    [InlineData("https://evil.example/v2.0", false)]
    [InlineData("https://evillab.example/v2.0", false)]
    [InlineData("https://signin.lab.example.evil.test/v2.0", false)]
    [InlineData("https://signin.lab.example@evil.test/v2.0", false)]
    [InlineData("file:///v2.0", false)]
    [InlineData("", false)]
    public void The_test_server_can_only_be_one_of_ours(string authority, bool allowed)
    {
        var options = Good();
        options.TestAuthority = authority;
        if (allowed) options.Validate();
        else Assert.Throws<InvalidOperationException>(options.Validate);
        Assert.Equal(MicrosoftSignIn.Test, options.Mode);
    }

    [Theory]
    [InlineData(4, "S-1-5-21-1-2-3")]
    [InlineData(481, "S-1-5-21-1-2-3")]
    [InlineData(60, "S-1-5-21-1-2")]
    [InlineData(60, "S-1-5-21-1-2-3-4")]
    [InlineData(60, "lab.example")]
    public void Odd_settings_stop_the_start(int minutes, string domain)
    {
        var options = Good();
        (options.SessionMinutes, options.OnPremisesDomain) = (minutes, domain);
        Assert.Throws<InvalidOperationException>(options.Validate);
    }
}

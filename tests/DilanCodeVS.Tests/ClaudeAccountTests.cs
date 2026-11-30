using DilanCodeVS.Core.Cli;
using Xunit;

namespace DilanCodeVS.Tests
{
    public class ClaudeAccountTests
    {
        [Fact]
        public void A_signed_in_subscription_is_summarised()
        {
            var status = ClaudeAccountStatus.Parse(
                "{\"loggedIn\":true,\"authMethod\":\"claude.ai\",\"email\":\"ana@example.com\",\"subscriptionType\":\"pro\",\"planTier\":\"max\",\"loginExpiresAt\":\"2030-01-01T00:00:00Z\"}");

            Assert.True(status.LoggedIn);
            Assert.Equal("Signed in as ana@example.com (Max plan).", status.Summary);
            Assert.Equal(2030, status.ExpiresAt?.Year);
        }

        [Fact]
        public void A_console_account_says_it_bills_the_api()
        {
            var status = ClaudeAccountStatus.Parse("Warning first\n{\"loggedIn\":true,\"authMethod\":\"console\"}");
            Assert.Equal("Signed in with an Anthropic Console account (API billing).", status.Summary);
        }

        [Theory]
        [InlineData("")]
        [InlineData("not json")]
        [InlineData("{\"loggedIn\":false}")]
        [InlineData("{ broken")]
        public void Anything_else_is_not_signed_in(string output)
        {
            var status = ClaudeAccountStatus.Parse(output);
            Assert.False(status.LoggedIn);
            Assert.Equal("Not signed in.", status.Summary);
        }
    }
}

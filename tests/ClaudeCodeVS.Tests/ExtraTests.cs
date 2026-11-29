using ClaudeCodeVS.Core.Cli;
using Xunit;

namespace ClaudeCodeVS.Tests
{
    public class ExtraTests
    {
        [Fact]
        public void Change_navigation_moves_across_files_and_wraps()
        {
            var changes = new[] { (@"C:\b.cs", 4), (@"C:\a.cs", 10), (@"C:\a.cs", 2) };

            Assert.Equal((@"C:\a.cs", 10), ReviewSet.Step(changes, @"C:\a.cs", 2, true));
            Assert.Equal((@"C:\b.cs", 4), ReviewSet.Step(changes, @"C:\a.cs", 10, true));
            Assert.Equal((@"C:\a.cs", 2), ReviewSet.Step(changes, @"C:\b.cs", 4, true));
            Assert.Equal((@"C:\b.cs", 4), ReviewSet.Step(changes, @"C:\a.cs", 2, false));
            Assert.Equal((@"C:\a.cs", 2), ReviewSet.Step(changes, null, -1, true));
            Assert.Null(ReviewSet.Step(new (string, int)[0], null, -1, true));
        }
    }
}

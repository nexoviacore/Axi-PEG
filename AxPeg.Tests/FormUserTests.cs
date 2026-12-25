using AxPeg.Services.FormRuntime;
using AxPeg.Services.Peg.Actions;
using Xunit;

namespace AxPeg.Tests
{
    /// <summary>The user a form session runs as (ArmAxpertRuntime.FormUser).</summary>
    public class FormUserTests
    {
        [Theory]
        [InlineData("", "amit")]
        [InlineData(" ", "amit")]
        [InlineData("ravi", "ravi")]
        public void FormUser_FallsBackToTheSessionUserOnlyWhenBlank(string userName, string expected) =>
            Assert.Equal(expected, ArmAxpertRuntime.FormUser(new PegActionsContext { UserName = userName, SessionUserName = "amit" }));

        [Fact]
        public void FormUser_OfAChildContext_IsTheSessionUser()
        {
            var parent = new PegActionsContext { UserName = "amit", SessionUserName = "amit" };

            PegActionsContext child = AxPegActionsEngine.ChildContext(parent, string.Empty, null);

            Assert.Equal(string.Empty, child.UserName);
            Assert.Equal("amit", ArmAxpertRuntime.FormUser(child));
        }
    }
}

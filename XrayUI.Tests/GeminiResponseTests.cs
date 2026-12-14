using XrayUI.Services;

namespace XrayUI.Tests
{
    public class GeminiResponseTests
    {
        [Theory]
        [InlineData("Paris, France", true)]
        [InlineData("Beijing, CHINA", false)]
        [InlineData("Hong Kong, China", true)]
        [InlineData("中国澳门", true)]
        [InlineData("Russia", false)]
        [InlineData("", false)]
        public void IsAvailable_UsesLocationInsideEncodedTable(string location, bool expected)
        {
            var body = $$"""
                )]}'

                [["wrb.fr","K4WWud","[[\"{{location}}\",null]]"]]
                """;
            Assert.Equal(expected, GeminiResponse.IsAvailable(body));
        }

        [Theory]
        [InlineData("no response")]
        [InlineData("[[]]")]
        [InlineData("[[0,0,123]]")]
        [InlineData("""[[0,0,"[]"]]""")]
        [InlineData("""[[0,0,"[{}]"]]""")]
        [InlineData("""[[0,0,"[[false]]"]]""")]
        public void IsAvailable_MissingOrNonStringCellReturnsFalse(string body)
        {
            Assert.False(GeminiResponse.IsAvailable(body));
        }
    }
}

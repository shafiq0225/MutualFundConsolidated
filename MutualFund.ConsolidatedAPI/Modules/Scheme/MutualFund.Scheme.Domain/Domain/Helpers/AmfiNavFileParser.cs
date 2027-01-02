using System.Globalization;

namespace MutualFund.Scheme.Domain.Helpers
{
    public sealed record ParsedAmfiNavRow(
        string FundCode,
        string FundName,
        string SchemeCode,
        string SchemeName,
        decimal Nav,
        DateTime NavDate);

    /// <summary>
    /// Parses semicolon-delimited AMFI NAVAll.txt content for a target set of scheme codes.
    /// </summary>
    public static class AmfiNavFileParser
    {
        private static readonly string[] DateFormats = { "dd-MMM-yyyy", "dd-MM-yyyy", "yyyy-MM-dd" };

        public static List<ParsedAmfiNavRow> ParseForSchemes(
            string fileContent,
            DateTime fallbackNavDate,
            IReadOnlySet<string> targetSchemeCodes)
        {
            var results = new List<ParsedAmfiNavRow>();
            if (string.IsNullOrWhiteSpace(fileContent) || targetSchemeCodes.Count == 0)
                return results;

            var lines = fileContent.Split(new[] { '\n', '\r' }, StringSplitOptions.RemoveEmptyEntries);
            var currentFundName = string.Empty;
            var currentFundCode = string.Empty;

            foreach (var rawLine in lines)
            {
                var trimmed = rawLine.Trim();
                if (string.IsNullOrWhiteSpace(trimmed))
                    continue;

                if (!trimmed.Contains(';'))
                {
                    currentFundName = trimmed;
                    currentFundCode = FundCodeGenerator.Generate(currentFundName);
                    continue;
                }

                var parts = trimmed.Split(';');
                if (parts.Length < 6)
                    continue;

                var schemeCode = parts[0].Trim();
                if (!targetSchemeCodes.Contains(schemeCode))
                    continue;

                var recordNavDate = fallbackNavDate.Date;
                var dateStr = parts[^1].Trim();
                if (DateTime.TryParseExact(
                        dateStr,
                        DateFormats,
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out var parsedDate))
                {
                    recordNavDate = parsedDate.Date;
                }

                var navStr = parts[^2].Trim();
                if (!decimal.TryParse(
                        navStr,
                        NumberStyles.Any,
                        CultureInfo.InvariantCulture,
                        out var nav)
                    || nav <= 0m)
                {
                    continue;
                }

                results.Add(new ParsedAmfiNavRow(
                    FundCode: currentFundCode,
                    FundName: currentFundName,
                    SchemeCode: schemeCode,
                    SchemeName: parts[3].Trim(),
                    Nav: nav,
                    NavDate: recordNavDate));
            }

            return results;
        }
    }
}

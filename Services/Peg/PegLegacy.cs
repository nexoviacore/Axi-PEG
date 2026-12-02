using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace AxPeg.Services.Peg
{
    /// <summary>
    /// Delphi/Axpert primitives used by the PEG Pascal modules, reproduced with the
    /// same edge-case behaviour (QuotedStr, GetNthString, TStringList, FieldByName ...).
    /// </summary>
    public static class PegLegacy
    {
        private static readonly Regex IdentifierPattern = new("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.Compiled);
        private static readonly Regex Numeric = new(@"^\s*-?\d+(\.\d+)?\s*$", RegexOptions.Compiled);

        /// <summary>Delphi QuotedStr: wraps in single quotes and doubles embedded quotes.</summary>
        public static string Q(string? value) => "'" + (value ?? string.Empty).Replace("'", "''") + "'";

        /// <summary>QuotedStr(LowerCase(value)).</summary>
        public static string QL(string? value) => Q((value ?? string.Empty).ToLowerInvariant());

        /// <summary>
        /// A numeric literal concatenated into SQL. The Pascal concatenated these raw; values
        /// that are not numbers are rejected here instead of being sent to the database
        /// (intentional parity deviation: avoids SQL injection and aborted transactions).
        /// </summary>
        public static string Num(string? value)
        {
            string text = (value ?? string.Empty).Trim();
            if (!Numeric.IsMatch(text))
            {
                throw new FormatException($"'{value}' is not a valid numeric value.");
            }

            return text;
        }

        /// <summary>A table or column name concatenated into SQL; must be a plain identifier.</summary>
        public static string Ident(string value)
        {
            if (!IdentifierPattern.IsMatch(value ?? string.Empty))
            {
                throw new ArgumentException($"'{value}' is not a valid SQL identifier.");
            }

            return value!;
        }

        /// <summary>TField.AsString through FieldByName: raises when the column does not exist.</summary>
        public static string Str(DataRow row, string column)
        {
            if (!row.Table.Columns.Contains(column))
            {
                throw new ArgumentException($"Field '{column}' not found");
            }

            object value = row[column];
            return value == DBNull.Value || value == null ? string.Empty : Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
        }

        /// <summary>FieldByName(...).AsString on the current record; '' when the dataset is empty.</summary>
        public static string Str(IReadOnlyList<DataRow> rows, string column) => rows.Count == 0 ? string.Empty : Str(rows[0], column);

        /// <summary>FieldByName(...).AsInteger; 0 for empty dataset or null.</summary>
        public static int Int(IReadOnlyList<DataRow> rows, string column)
        {
            string text = Str(rows, column);
            if (string.IsNullOrWhiteSpace(text))
            {
                return 0;
            }

            return (int)decimal.Parse(text, NumberStyles.Number, CultureInfo.InvariantCulture);
        }

        /// <summary>FloatToStr for record ids.</summary>
        public static string FloatToStr(double value) => value.ToString("0.###############", CultureInfo.InvariantCulture);

        /// <summary>Axpert gf.GetNthString(value, n, separator): 1-based token, '' when absent.</summary>
        public static string GetNthString(string? value, int n, string separator = ",")
        {
            if (string.IsNullOrEmpty(value) || n < 1)
            {
                return string.Empty;
            }

            string[] parts = value.Split(new[] { separator }, StringSplitOptions.None);
            return n <= parts.Length ? parts[n - 1] : string.Empty;
        }

        /// <summary>IsValidVariableName from uAxPEG: every character is a letter, digit or underscore.</summary>
        public static bool IsValidVariableName(string s) =>
            s.All(c => (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '_');

        /// <summary>DeleteCharAtIndex (1-based).</summary>
        public static string DeleteCharAtIndex(string s, int index) =>
            index < 1 || index > s.Length ? s : s.Remove(index - 1, 1);

        /// <summary>ToInClause: "a, b" becomes "'a','b'".</summary>
        public static string ToInClause(string input) =>
            string.Join(",", (input ?? string.Empty).Split(',').Select(item => item.Trim()).Where(item => item.Length > 0).Select(Q));

        /// <summary>UserExists: comma-separated list membership.</summary>
        public static bool UserExists(string userList, string user) => ("," + userList + ",").Contains("," + user + ",", StringComparison.Ordinal);

        /// <summary>ReplaceValueInString from uAxPEG (Pascal semantics, including the trailing comma for empty input).</summary>
        public static string ReplaceValueInString(string originalStr, string variableName, string newValue)
        {
            int startIndex = originalStr.IndexOf(variableName, StringComparison.Ordinal);
            if (startIndex >= 0)
            {
                int endIndex = originalStr.IndexOf(',', startIndex);
                if (endIndex < 0)
                {
                    endIndex = originalStr.Length;
                }

                return originalStr.Substring(0, startIndex) + variableName + "=" + newValue + originalStr.Substring(endIndex);
            }

            return variableName + "=" + newValue + "," + originalStr;
        }

        /// <summary>TStringList.Text assignment: splits on CR, LF or CRLF.</summary>
        public static List<string> SplitLines(string text)
        {
            var lines = new List<string>();
            if (string.IsNullOrEmpty(text))
            {
                return lines;
            }

            var current = new StringBuilder();
            for (int i = 0; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\r' || c == '\n')
                {
                    lines.Add(current.ToString());
                    current.Clear();
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }
                }
                else
                {
                    current.Append(c);
                }
            }

            if (current.Length > 0)
            {
                lines.Add(current.ToString());
            }

            return lines;
        }

        /// <summary>TStringList.Text read: every line followed by CRLF.</summary>
        public static string JoinLines(IEnumerable<string> lines) => string.Concat(lines.Select(line => line + "\r\n"));

        /// <summary>
        /// TStringList.CommaText with StrictDelimiter = True: an item is double-quoted only
        /// when it contains a comma or a double quote.
        /// </summary>
        public static string CommaText(IEnumerable<string> items) =>
            string.Join(",", items.Select(item => item.Contains(',') || item.Contains('"') ? "\"" + item.Replace("\"", "\"\"") + "\"" : item));

        /// <summary>
        /// ConvertTimestampToDateTime: 'yyyyMMddHHmmssfff' to the Axpert short date and long time format.
        /// Raises (like StrToInt) when the timestamp is not numeric.
        /// </summary>
        public static string ConvertTimestampToDateTime(string timestamp, string delphiShortDateFormat, string delphiLongTimeFormat)
        {
            int year = int.Parse(Copy(timestamp, 1, 4), CultureInfo.InvariantCulture);
            int month = int.Parse(Copy(timestamp, 5, 2), CultureInfo.InvariantCulture);
            int day = int.Parse(Copy(timestamp, 7, 2), CultureInfo.InvariantCulture);
            int hour = int.Parse(Copy(timestamp, 9, 2), CultureInfo.InvariantCulture);
            int minute = int.Parse(Copy(timestamp, 11, 2), CultureInfo.InvariantCulture);
            int second = int.Parse(Copy(timestamp, 13, 2), CultureInfo.InvariantCulture);
            int ms = int.Parse(Copy(timestamp, 15, 3), CultureInfo.InvariantCulture);

            string result = string.Format(CultureInfo.InvariantCulture, "{0,4}/{1:00}/{2:00} {3:00}:{4:00}:{5:00}", year, month, day, hour, minute, second);
            try
            {
                var date = new DateTime(year, month, day, hour, minute, second, ms);
                result = date.ToString(DelphiToDotNetFormat(delphiShortDateFormat, isTime: false), CultureInfo.InvariantCulture) + " " +
                         date.ToString(DelphiToDotNetFormat(delphiLongTimeFormat, isTime: true), CultureInfo.InvariantCulture);
            }
            catch (ArgumentException)
            {
            }
            catch (FormatException)
            {
            }

            return result;
        }

        /// <summary>
        /// DeleteAndAddValue: removes every occurrence of a value from a comma list and puts
        /// another value first. Uses TStringList.DelimitedText with the default
        /// (non-strict) delimiter, so spaces also separate items and items are quoted on output.
        /// </summary>
        public static string DeleteAndAddValue(string originalString, string valueToDelete, string valueToAdd)
        {
            List<string> items = ParseDelimitedText(originalString, ',', '"');
            items.RemoveAll(item => item == valueToDelete);
            items.Insert(0, valueToAdd);
            return string.Join(",", items.Select(item => QuoteDelimitedItem(item, ',', '"')));
        }

        /// <summary>
        /// SplitString from FetchAmendForLoadData. For '~' a closing delimiter is appended first,
        /// so a trailing empty column is kept; for other delimiters a trailing empty part is dropped.
        /// </summary>
        public static List<string> SplitString(string str, string delimiter)
        {
            if (delimiter == "~")
            {
                str += "~";
            }

            var result = new List<string>();
            int start = 0;
            int end = str.IndexOf(delimiter, start, StringComparison.Ordinal);
            while (end >= 0)
            {
                result.Add(str.Substring(start, end - start));
                start = end + delimiter.Length;
                end = str.IndexOf(delimiter, start, StringComparison.Ordinal);
            }

            if (start < str.Length)
            {
                result.Add(str.Substring(start));
            }

            return result;
        }

        /// <summary>TStrings.SetDelimitedText with StrictDelimiter = False.</summary>
        public static List<string> ParseDelimitedText(string text, char delimiter, char quoteChar)
        {
            var items = new List<string>();
            int p = 0;
            int length = text.Length;
            bool IsSpace(int i) => i < length && text[i] >= '\u0001' && text[i] <= ' ';

            while (IsSpace(p))
            {
                p++;
            }

            while (p < length)
            {
                string item;
                if (text[p] == quoteChar)
                {
                    var builder = new StringBuilder();
                    p++;
                    while (p < length)
                    {
                        if (text[p] == quoteChar)
                        {
                            if (p + 1 < length && text[p + 1] == quoteChar)
                            {
                                builder.Append(quoteChar);
                                p += 2;
                                continue;
                            }

                            p++;
                            break;
                        }

                        builder.Append(text[p]);
                        p++;
                    }

                    item = builder.ToString();
                }
                else
                {
                    int start = p;
                    while (p < length && text[p] > ' ' && text[p] != delimiter)
                    {
                        p++;
                    }

                    item = text.Substring(start, p - start);
                }

                items.Add(item);
                while (IsSpace(p))
                {
                    p++;
                }

                if (p < length && text[p] == delimiter)
                {
                    if (p + 1 >= length)
                    {
                        items.Add(string.Empty);
                    }

                    do
                    {
                        p++;
                    }
                    while (IsSpace(p));
                }
            }

            return items;
        }

        private static string QuoteDelimitedItem(string item, char delimiter, char quoteChar)
        {
            bool needsQuote = item.Length == 0 || item.Any(c => c <= ' ' || c == delimiter || c == quoteChar);
            return needsQuote
                ? quoteChar + item.Replace(quoteChar.ToString(), new string(quoteChar, 2)) + quoteChar
                : item;
        }

        /// <summary>
        /// FillDynamicParams: replaces each ':name' token. The scan runs on a working copy in which
        /// unresolved names are replaced by ' name' (so they are not found again), while the result
        /// only receives the resolved values, at the positions found in the working copy.
        /// </summary>
        public static string FillDynamicParams(string inputStr, Func<string, string> resolve)
        {
            if (inputStr.Trim() == string.Empty || !inputStr.Contains(':'))
            {
                return inputStr;
            }

            string working = inputStr;
            string original = inputStr;
            while (true)
            {
                int p1 = working.IndexOf(':') + 1; // 1-based, as Pos()
                if (p1 == 0)
                {
                    break;
                }

                string after = working.Substring(p1);
                int count = 0;
                while (count < after.Length && IsValidVariableName(after[count].ToString()))
                {
                    count++;
                }

                string name = Copy(working, p1 + 1, count);
                string value = name != string.Empty ? resolve(name) ?? string.Empty : string.Empty;

                working = working.Remove(p1 - 1, Math.Min(count + 1, working.Length - (p1 - 1)));
                working = working.Insert(Math.Min(p1 - 1, working.Length), value == string.Empty ? " " + name : value);
                if (value != string.Empty)
                {
                    original = original.Remove(p1 - 1, Math.Min(count + 1, original.Length - (p1 - 1)));
                    original = original.Insert(Math.Min(p1 - 1, original.Length), value);
                }
            }

            return original;
        }

        /// <summary>
        /// Axpert GetJsonValue(json, section, key, '', '', ''): the value of json[section][key] as text,
        /// '' when the section or key is missing. The Axpert source is not available; this matches
        /// how every call in the PEG units uses it (all with the three trailing arguments empty).
        /// </summary>
        public static string GetJsonValue(System.Text.Json.Nodes.JsonObject? root, string section, string key)
        {
            if (root == null || root[section] is not System.Text.Json.Nodes.JsonObject sectionObject)
            {
                return string.Empty;
            }

            return JsonText(sectionObject[key]);
        }

        /// <summary>TJSONValue.Value: the text of a string or number, '' for null, objects and arrays.</summary>
        public static string JsonText(System.Text.Json.Nodes.JsonNode? node)
        {
            if (node is System.Text.Json.Nodes.JsonValue value)
            {
                if (value.TryGetValue(out string? text))
                {
                    return text ?? string.Empty;
                }

                return value.ToJsonString();
            }

            return string.Empty;
        }

        /// <summary>Delphi Copy(s, index, count) with 1-based index and clamping.</summary>
        public static string Copy(string s, int index, int count)
        {
            int start = Math.Max(index - 1, 0);
            if (start >= s.Length || count <= 0)
            {
                return string.Empty;
            }

            return s.Substring(start, Math.Min(count, s.Length - start));
        }

        /// <summary>
        /// SysUtils.StrToDateTime with the session's short date format: the date order (D/M/Y)
        /// comes from the format, parts are split on the date separator, the year may have 2
        /// digits (TwoDigitYearCenturyWindow 50) and an hh:nn[:ss[.zzz]] time may follow.
        /// Raises FormatException (EConvertError) for anything else.
        /// </summary>
        public static DateTime StrToDateTime(string value, string delphiShortDateFormat, char dateSeparator)
        {
            FormatException Invalid() => new($"'{value}' is not a valid date and time");

            string text = value.Trim();
            string datePart = text;
            string timePart = string.Empty;
            int space = text.IndexOf(' ');
            if (space >= 0)
            {
                datePart = text.Substring(0, space);
                timePart = text.Substring(space + 1).Trim();
            }

            string order = new string(delphiShortDateFormat.ToLowerInvariant().Where(c => c == 'd' || c == 'm' || c == 'y').Distinct().ToArray());
            string[] parts = datePart.Split(dateSeparator);
            if (parts.Length != 3 || order.Length != 3)
            {
                throw Invalid();
            }

            int day = 0, month = 0, year = 0;
            bool twoDigitYear = false;
            for (int i = 0; i < 3; i++)
            {
                if (parts[i].Length == 0 || !int.TryParse(parts[i], NumberStyles.None, CultureInfo.InvariantCulture, out int number))
                {
                    throw Invalid();
                }

                switch (order[i])
                {
                    case 'd': day = number; break;
                    case 'm': month = number; break;
                    default:
                        year = number;
                        twoDigitYear = parts[i].Length <= 2;
                        break;
                }
            }

            if (twoDigitYear)
            {
                int now = DateTime.Now.Year;
                year += now - now % 100;
                if (year < now - 50)
                {
                    year += 100;
                }
            }

            TimeSpan time = TimeSpan.Zero;
            if (timePart != string.Empty)
            {
                string[] clock = timePart.Split(':');
                if (clock.Length < 2 || clock.Length > 3)
                {
                    throw Invalid();
                }

                string[] secondsAndMs = clock.Length == 3 ? clock[2].Split('.') : new[] { "0" };
                if (!int.TryParse(clock[0], NumberStyles.None, CultureInfo.InvariantCulture, out int hour) ||
                    !int.TryParse(clock[1], NumberStyles.None, CultureInfo.InvariantCulture, out int minute) ||
                    !int.TryParse(secondsAndMs[0], NumberStyles.None, CultureInfo.InvariantCulture, out int second))
                {
                    throw Invalid();
                }

                int ms = secondsAndMs.Length > 1 && int.TryParse(secondsAndMs[1], NumberStyles.None, CultureInfo.InvariantCulture, out int parsedMs) ? parsedMs : 0;
                if (hour > 23 || minute > 59 || second > 59 || ms > 999)
                {
                    throw Invalid();
                }

                time = new TimeSpan(0, hour, minute, second, ms);
            }

            try
            {
                return new DateTime(year, month, day).Add(time);
            }
            catch (ArgumentOutOfRangeException)
            {
                throw Invalid();
            }
        }

        private static string DelphiToDotNetFormat(string format, bool isTime)
        {
            var builder = new StringBuilder();
            bool afterHour = false;
            foreach (char c in format)
            {
                char lower = char.ToLowerInvariant(c);
                switch (lower)
                {
                    case 'y':
                        builder.Append('y');
                        afterHour = false;
                        break;
                    case 'd':
                        builder.Append('d');
                        afterHour = false;
                        break;
                    case 'm':
                        builder.Append(isTime || afterHour ? 'm' : 'M');
                        break;
                    case 'h':
                        builder.Append('H');
                        afterHour = true;
                        break;
                    case 'n':
                        builder.Append('m');
                        break;
                    case 's':
                        builder.Append('s');
                        afterHour = false;
                        break;
                    case 'z':
                        builder.Append('f');
                        break;
                    default:
                        builder.Append(c);
                        break;
                }
            }

            return builder.ToString();
        }
    }
}

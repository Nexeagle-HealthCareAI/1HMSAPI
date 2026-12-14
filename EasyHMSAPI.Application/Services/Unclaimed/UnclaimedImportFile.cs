using ClosedXML.Excel;

namespace EasyHMSAPI.Application.Services.Unclaimed
{
    /// <summary>
    /// The Excel (or CSV) file the field team fills in to add many unclaimed doctors at once: the template to download, and reading a
    /// filled-in file into rows. Headers are matched loosely ("Doctor", "Doctor name", "Name" all work); unknown columns are ignored.
    /// Nothing is checked here: UnclaimedAdminService.ImportAsync checks every row and saves only when asked.
    /// </summary>
    public static class UnclaimedImportFile
    {
        public static readonly string[] TemplateHeaders =
        {
            "Doctor name", "Specialty", "Qualifications", "Clinic name", "Address", "Town", "Reception phone", "OPD days", "From", "To", "Fee", "Source",
            "Doctor's phones", "More clinic phones",
        };

        private static readonly Dictionary<string, string[]> Aliases = new()
        {
            ["DoctorName"] = new[] { "doctor name", "doctor", "name", "dr name" },
            ["Specialty"] = new[] { "specialty", "speciality", "specialisation", "specialization", "department" },
            ["Qualifications"] = new[] { "qualifications", "qualification", "degrees", "degree" },
            ["ClinicName"] = new[] { "clinic name", "clinic", "hospital", "hospital name", "nursing home" },
            ["Address"] = new[] { "address", "clinic address" },
            ["City"] = new[] { "town", "city", "district" },
            ["ReceptionPhone"] = new[] { "reception phone", "phone", "clinic phone", "reception", "contact" },
            ["Days"] = new[] { "opd days", "days", "opd" },
            ["From"] = new[] { "from", "start", "opd from", "start time" },
            ["To"] = new[] { "to", "end", "opd to", "end time" },
            ["Fee"] = new[] { "fee", "fees", "consultation fee" },
            ["Source"] = new[] { "source", "where from" },
            // Team-only numbers, up to three in a cell, separated by commas or slashes.
            ["DoctorPhones"] = new[] { "doctor's phones", "doctor's phone", "doctors phones", "doctor phones", "doctor phone", "doctor's mobile", "doctor mobile", "doctor's numbers", "doctor numbers" },
            ["OtherClinicPhones"] = new[] { "more clinic phones", "other clinic phones", "clinic phones", "more phones", "other phones", "other numbers" },
        };

        private static string Norm(string? s) => string.Join(' ', (s ?? "").Trim().ToLowerInvariant().Replace('_', ' ').Replace('.', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries));

        public static string? Field(string? header)
        {
            var h = Norm(header);
            foreach (var (field, names) in Aliases) if (names.Contains(h)) return field;
            return null;
        }

        /// <summary>The template: one header row and one example row the person overwrites.</summary>
        public static byte[] Template()
        {
            using var wb = new XLWorkbook();
            var ws = wb.Worksheets.Add("Doctors");
            for (var i = 0; i < TemplateHeaders.Length; i++) ws.Cell(1, i + 1).Value = TemplateHeaders[i];
            var example = new[] { "Dr. Example Name", "Urologist", "MBBS, MS, MCh", "Example Clinic", "Main Road", "Purnea", "06454-000000", "Mon-Sat", "10:00", "14:00", "400", "field_visit", "", "" };
            for (var i = 0; i < example.Length; i++) ws.Cell(2, i + 1).Value = example[i];
            using var ms = new MemoryStream();
            wb.SaveAs(ms);
            return ms.ToArray();
        }

        public static List<ImportRow> Read(Stream stream, string fileName)
        {
            var ext = Path.GetExtension(fileName).ToLowerInvariant();
            var table = ext switch
            {
                ".xlsx" => ReadXlsx(stream),
                ".csv" => ReadCsv(stream),
                _ => throw new InvalidOperationException("Upload the .xlsx template, or a .csv saved from it."),
            };
            if (table.Count == 0) return new();
            var map = new Dictionary<int, string>();
            for (var c = 0; c < table[0].Count; c++)
            {
                var f = Field(table[0][c]);
                if (f != null && !map.ContainsValue(f)) map[c] = f;
            }
            var rows = new List<ImportRow>();
            for (var r = 1; r < table.Count; r++)
            {
                string? Get(string f) => map.Where(m => m.Value == f).Select(m => m.Key < table[r].Count ? table[r][m.Key].Trim() : null).FirstOrDefault() is { Length: > 0 } v ? v : null;
                if (table[r].All(string.IsNullOrWhiteSpace)) continue;
                rows.Add(new ImportRow
                {
                    Row = r + 1, DoctorName = Get("DoctorName"), Specialty = Get("Specialty"), Qualifications = Get("Qualifications"), ClinicName = Get("ClinicName"),
                    Address = Get("Address"), City = Get("City"), ReceptionPhone = Get("ReceptionPhone"), Days = Get("Days"), From = Time(Get("From")), To = Time(Get("To")),
                    Fee = decimal.TryParse(Get("Fee"), System.Globalization.NumberStyles.Number, System.Globalization.CultureInfo.InvariantCulture, out var fee) ? fee : null,
                    Source = Get("Source"), DoctorPhones = Get("DoctorPhones"), OtherClinicPhones = Get("OtherClinicPhones"),
                });
            }
            return rows;
        }

        /// <summary>Excel stores 10:00 as a fraction of a day; "0.416666" becomes "10:00". Text times pass through.</summary>
        public static string? Time(string? v)
        {
            if (v == null) return null;
            if (double.TryParse(v, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var d) && d > 0 && d < 1)
                return TimeSpan.FromMinutes(Math.Round(d * 24 * 60)).ToString(@"hh\:mm");
            if (TimeSpan.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, out var ts) && ts > TimeSpan.Zero && ts < TimeSpan.FromDays(1))
                return ts.ToString(@"hh\:mm");
            if (DateTime.TryParse(v, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var dt) && v.Contains(' '))
                return dt.ToString("HH:mm");
            return v;
        }

        private static List<List<string>> ReadXlsx(Stream stream)
        {
            using var wb = new XLWorkbook(stream);
            var ws = wb.Worksheets.First();
            var used = ws.RangeUsed();
            if (used == null) return new();
            var lastCol = used.LastColumn().ColumnNumber();
            var result = new List<List<string>>();
            foreach (var row in used.RowsUsed())
            {
                var cells = new List<string>();
                for (var c = 1; c <= lastCol; c++) cells.Add(ws.Cell(row.RowNumber(), c).GetString());
                result.Add(cells);
            }
            return result;
        }

        private static List<List<string>> ReadCsv(Stream stream)
        {
            using var reader = new StreamReader(stream);
            var result = new List<List<string>>();
            string? line;
            while ((line = reader.ReadLine()) != null)
            {
                var fields = new List<string>();
                var cur = new System.Text.StringBuilder();
                var quoted = false;
                for (var i = 0; i < line.Length; i++)
                {
                    var ch = line[i];
                    if (quoted)
                    {
                        if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { cur.Append('"'); i++; }
                        else if (ch == '"') quoted = false;
                        else cur.Append(ch);
                    }
                    else if (ch == '"') quoted = true;
                    else if (ch == ',') { fields.Add(cur.ToString()); cur.Clear(); }
                    else cur.Append(ch);
                }
                fields.Add(cur.ToString());
                result.Add(fields);
            }
            return result;
        }
    }
}

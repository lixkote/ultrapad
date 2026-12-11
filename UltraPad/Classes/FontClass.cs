using Microsoft.Graphics.Canvas.Text;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;

namespace UltraPad.Classes
{
    public class FontClass
    {
        public FontClass() { }

        public List<string> Fonts => AllFonts();

        private static List<string> _fonts;

        // The font list the way WordPad shows it: every Windows (GDI) font family, so the weights
        // that are separate families there show up on their own, e.g. "Segoe UI Semibold",
        // "Segoe UI Light" or "Assistant Medium", next to the plain family names. The editor (and
        // WordPad, when the file is opened there) understands these names directly.
        public static List<string> AllFonts()
        {
            if (_fonts != null) return _fonts;

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (string family in CanvasTextFormat.GetSystemFontFamilies()) names.Add(family);
            }
            catch (Exception ex)
            {
                Debug.WriteLine("FontClass families: " + ex.Message);
            }

            try
            {
                using (CanvasFontSet set = CanvasFontSet.GetSystemFontSet())
                {
                    foreach (CanvasFontFace face in set.Fonts)
                    {
                        try
                        {
                            IReadOnlyDictionary<string, string> win32 = face.GetInformationalStrings(CanvasFontInformation.Win32FamilyNames);
                            string name = PickName(win32);
                            if (!string.IsNullOrWhiteSpace(name)) names.Add(name.Trim());
                        }
                        catch
                        {
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine("FontClass Win32 names: " + ex.Message);
            }

            _fonts = names.Where(n => !n.StartsWith("@", StringComparison.Ordinal))
                          .OrderBy(n => n, StringComparer.CurrentCultureIgnoreCase)
                          .ToList();
            return _fonts;
        }

        private static string PickName(IReadOnlyDictionary<string, string> names)
        {
            if (names == null || names.Count == 0) return null;
            foreach (KeyValuePair<string, string> pair in names)
            {
                if (string.Equals(pair.Key, "en-us", StringComparison.OrdinalIgnoreCase)) return pair.Value;
            }
            foreach (KeyValuePair<string, string> pair in names)
            {
                if (pair.Key.StartsWith("en", StringComparison.OrdinalIgnoreCase)) return pair.Value;
            }
            return names.Values.FirstOrDefault();
        }
    }
}

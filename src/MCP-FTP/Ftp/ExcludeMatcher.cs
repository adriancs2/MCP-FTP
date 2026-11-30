using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace MCP_FTP.Ftp
{
    public class ExcludeMatcher
    {
        private readonly List<Rule> _rules = new List<Rule>();

        private class Rule
        {
            public bool DirOnly;
            public bool HasSlash;
            public Regex ExactPattern;
            public Regex SubpathPattern;
            public Regex SegmentPattern;
        }

        public ExcludeMatcher(string excludeConfigText, string localRoot = null)
        {
            if (string.IsNullOrWhiteSpace(excludeConfigText))
                return;

            string normRoot = string.IsNullOrEmpty(localRoot)
                ? null
                : localRoot.Replace('\\', '/').TrimEnd('/') + "/";

            var lines = excludeConfigText.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries);
            foreach (string raw in lines)
            {
                string line = raw.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith("#"))
                    continue;

                line = line.Replace('\\', '/');

                // Allow users/AI to paste absolute paths inside localRoot
                if (normRoot != null && line.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase))
                    line = line.Substring(normRoot.Length);

                line = line.TrimStart('/');
                if (string.IsNullOrEmpty(line))
                    continue;

                bool dirOnly = line.EndsWith("/");
                string clean = line.TrimEnd('/');
                if (string.IsNullOrEmpty(clean))
                    continue;

                bool hasSlash = clean.Contains("/");
                if (hasSlash)
                {
                    string escaped = Regex.Escape(clean).Replace("\\*", ".*").Replace("\\?", ".");
                    _rules.Add(new Rule
                    {
                        DirOnly = dirOnly,
                        HasSlash = true,
                        ExactPattern = new Regex("^" + escaped + "$", RegexOptions.IgnoreCase | RegexOptions.Compiled),
                        SubpathPattern = new Regex("^" + escaped + "/.*$", RegexOptions.IgnoreCase | RegexOptions.Compiled)
                    });
                }
                else
                {
                    string segEscaped = Regex.Escape(clean).Replace("\\*", "[^/]*").Replace("\\?", "[^/]");
                    _rules.Add(new Rule
                    {
                        DirOnly = dirOnly,
                        HasSlash = false,
                        SegmentPattern = new Regex("^" + segEscaped + "$", RegexOptions.IgnoreCase | RegexOptions.Compiled)
                    });
                }
            }
        }

        public bool IsExcluded(string relativePath, bool isDirectory = false)
        {
            if (string.IsNullOrEmpty(relativePath))
                return false;

            string norm = relativePath.Replace('\\', '/').Trim('/');
            if (string.IsNullOrEmpty(norm))
                return false;

            string[] segments = norm.Split('/');

            foreach (var r in _rules)
            {
                if (r.HasSlash)
                {
                    // Anything nested inside an excluded directory path is always excluded
                    if (r.SubpathPattern.IsMatch(norm))
                        return true;

                    if (r.ExactPattern.IsMatch(norm) && (!r.DirOnly || isDirectory))
                        return true;
                }
                else
                {
                    // Parent segments are always directories (e.g. "vendor/node_modules/pkg/index.js" matches "node_modules/")
                    for (int i = 0; i < segments.Length - 1; i++)
                    {
                        if (r.SegmentPattern.IsMatch(segments[i]))
                            return true;
                    }

                    // Leaf segment respects DirOnly (so "temp_dir/" excludes directory "temp_dir" without excluding a plain file "temp_dir")
                    string leaf = segments[segments.Length - 1];
                    if (r.SegmentPattern.IsMatch(leaf) && (!r.DirOnly || isDirectory))
                        return true;
                }
            }

            return false;
        }
    }
}

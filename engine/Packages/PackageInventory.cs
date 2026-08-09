using System.Security.Principal;
using System.Text;
using System.Xml;
using Microsoft.Win32;
using M2M.Engine.Native;
using M2M.Engine.Rpc;

namespace M2M.Engine.Packages;

/// <summary>
/// T3. Enumerates AppX/MSIX packages and -- the part that actually matters --
/// resolves install scope correctly.
///
/// THE DISTINCTION
/// ---------------
/// A package can be present in two independent ways:
///
///   * Per-user   -- installed into a specific user's package repository. Removing
///                   it for one user leaves it installed for every other user.
///   * Provisioned -- staged in the system image. Every NEWLY created profile gets
///                   it installed automatically at first sign-in.
///
/// These are not "the same thing at different scopes". They live in different
/// registry hives, are removed by different APIs, and a package can be in either,
/// both, or (after a partial removal) neither-but-still-present. Getting this
/// wrong is precisely how a tool ships that appears to remove Solitaire and then
/// has it reappear on a fresh profile -- the T4 gate.
///
/// WHY THE REGISTRY AND NOT THE WinRT PackageManager
/// -------------------------------------------------
/// Windows.Management.Deployment.PackageManager is the ergonomic API, but it is a
/// WinRT projection. Consuming it means CsWinRT, which means a projection assembly
/// and generated interop that is fragile under NativeAOT (Section 2.4 requires a
/// standalone native binary). The AppxAllUserStore hive is a documented, stable,
/// user-readable source for exactly the scope information we need, and reading it
/// costs no dependency at all.
/// </summary>
public sealed class PackageInventory
{
    private const string AllUserStore = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore";
    private const string UserRepository =
        @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";

    private readonly MetadataCatalog _catalog;
    private readonly List<string> _warnings = [];

    public PackageInventory(MetadataCatalog catalog) => _catalog = catalog;

    public IReadOnlyList<string> Warnings => _warnings;

    public PackageListResult List()
    {
        var byFamily = new Dictionary<string, PackageDto>(StringComparer.OrdinalIgnoreCase);

        var provisioned = ReadProvisioned();
        var perUser = ReadPerUser();
        var deprovisioned = ReadDeprovisioned();
        var details = ReadCurrentUserDetails();

        foreach (var fullName in provisioned)
            Upsert(byFamily, fullName, details, dto => dto.Scope.Provisioned = true);

        foreach (var (sid, fullNames) in perUser)
        {
            string who = ResolveAccountName(sid);
            foreach (var fullName in fullNames)
                Upsert(byFamily, fullName, details, dto =>
                {
                    dto.Scope.PerUser = true;
                    if (!dto.Scope.InstalledFor.Contains(who)) dto.Scope.InstalledFor.Add(who);
                });
        }

        // The AppxAllUserStore\<SID> hive only records packages registered the
        // legacy way. On modern Windows (11 24H2) many Store apps -- Solitaire
        // among them -- register ONLY in the current user's package repository and
        // never appear under that SID key. That repository is therefore a
        // first-class source, not just a place to look up display names. Resource
        // and split packages are dropped for free (their full names have no "__"
        // separator, so PackageName.TryParse rejects them); frameworks and runtimes
        // are filtered by name so the list stays to things a person recognises.
        string me = CurrentUserName();
        foreach (var fullName in details.Keys)
        {
            if (!PackageName.TryParse(fullName, out var parsed)) continue;
            if (IsFrameworkName(parsed.Name)) continue;

            Upsert(byFamily, fullName, details, dto =>
            {
                dto.Scope.PerUser = true;
                if (!dto.Scope.InstalledFor.Contains(me)) dto.Scope.InstalledFor.Add(me);
            });
        }

        foreach (var dto in byFamily.Values)
        {
            dto.Scope.Deprovisioned = deprovisioned.Contains(dto.FamilyName);
            _catalog.Apply(dto);
        }

        return new PackageListResult
        {
            Items = byFamily.Values
                .OrderBy(p => p.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                .ToList(),
            CatalogVersion = _catalog.Version,
            Warnings = _warnings,
        };
    }

    private void Upsert(Dictionary<string, PackageDto> map, string fullName,
                        Dictionary<string, UserPackageDetail> details, Action<PackageDto> mutate)
    {
        if (!PackageName.TryParse(fullName, out var parsed)) return;

        if (!map.TryGetValue(parsed.FamilyName, out var dto))
        {
            UserPackageDetail? detail = details.TryGetValue(fullName, out var d0) ? d0 : null;

            dto = new PackageDto
            {
                FamilyName = parsed.FamilyName,
                FullName = fullName,
                Version = parsed.Version,
                Publisher = parsed.PublisherId,
                // Fallback only. The catalogue overrides this, and the manifest
                // beats both when readable. Never show the identifier in the list.
                DisplayName = detail?.DisplayName is { Length: > 0 } d && !d.StartsWith('@')
                    ? d
                    : Humanise(parsed.Name),
                InstallPath = detail?.RootFolder,
            };

            if (detail?.DisplayName is { Length: > 0 } indirect && indirect.StartsWith('@'))
            {
                var resolved = ResolveIndirectString(indirect);
                if (resolved is { Length: > 0 }) dto.DisplayName = resolved;
            }

            if (dto.InstallPath is { Length: > 0 })
                dto.IconPath = TryFindLogo(dto.InstallPath);

            map[parsed.FamilyName] = dto;
        }
        else if (CompareVersions(parsed.Version, dto.Version) > 0)
        {
            // Keep the newest full name: removal must target the version actually present.
            dto.FullName = fullName;
            dto.Version = parsed.Version;
        }

        mutate(dto);
    }

    // -----------------------------------------------------------------------
    // Registry reads
    // -----------------------------------------------------------------------

    private HashSet<string> ReadProvisioned()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(AllUserStore + @"\Applications");
            if (key is null)
            {
                _warnings.Add("The provisioned-package list could not be read; scope may be incomplete.");
                return set;
            }
            foreach (var sub in key.GetSubKeyNames()) set.Add(sub);
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            _warnings.Add("Access denied reading provisioned packages.");
        }
        return set;
    }

    private Dictionary<string, List<string>> ReadPerUser()
    {
        var map = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var store = Registry.LocalMachine.OpenSubKey(AllUserStore);
            if (store is null) return map;

            foreach (var sub in store.GetSubKeyNames())
            {
                // Only SID-shaped subkeys are per-user install lists. The others
                // (Applications, Deprovisioned, EndOfLife, InboxApplications) are
                // machine-scope and must not be counted as a user.
                if (!sub.StartsWith("S-1-", StringComparison.OrdinalIgnoreCase)) continue;

                using var userKey = store.OpenSubKey(sub);
                if (userKey is null) continue;

                var names = userKey.GetSubKeyNames().ToList();
                if (names.Count > 0) map[sub] = names;
            }
        }
        catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException)
        {
            _warnings.Add("Access denied reading per-user package scope; only the current user is shown.");
        }
        return map;
    }

    private HashSet<string> ReadDeprovisioned()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(AllUserStore + @"\Deprovisioned");
            if (key is null) return set;
            foreach (var sub in key.GetSubKeyNames()) set.Add(sub);
        }
        catch { /* absent on a machine where nothing was ever deprovisioned */ }
        return set;
    }

    private readonly record struct UserPackageDetail(string? DisplayName, string? RootFolder);

    private Dictionary<string, UserPackageDetail> ReadCurrentUserDetails()
    {
        var map = new Dictionary<string, UserPackageDetail>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var repo = Registry.CurrentUser.OpenSubKey(UserRepository);
            if (repo is null) return map;

            foreach (var fullName in repo.GetSubKeyNames())
            {
                using var pkg = repo.OpenSubKey(fullName);
                if (pkg is null) continue;
                map[fullName] = new UserPackageDetail(
                    pkg.GetValue("DisplayName") as string,
                    pkg.GetValue("PackageRootFolder") as string);
            }
        }
        catch { /* best effort: names fall back to the humanised identifier */ }
        return map;
    }

    // -----------------------------------------------------------------------
    // Display name resolution
    // -----------------------------------------------------------------------

    /// <summary>
    /// Package display names are frequently stored as an indirect resource
    /// reference (@{PackageFullName?ms-resource://...}). SHLoadIndirectString is
    /// the documented way to turn one into the localised string the user sees in
    /// Start -- which is the whole point of "Solitaire, not
    /// Microsoft.MicrosoftSolitaireCollection".
    /// </summary>
    private static string? ResolveIndirectString(string reference)
    {
        try
        {
            var buffer = new StringBuilder(1024);
            int hr = Win32.SHLoadIndirectString(reference, buffer, buffer.Capacity, IntPtr.Zero);
            return hr == 0 && buffer.Length > 0 ? buffer.ToString() : null;
        }
        catch (DllNotFoundException) { return null; }
    }

    /// <summary>
    /// Last-resort readable name derived from the identifier: strips the publisher
    /// prefix and splits camel case. "Microsoft.MicrosoftSolitaireCollection" ->
    /// "Microsoft Solitaire Collection". Only used when neither the catalogue nor
    /// the resource string is available.
    /// </summary>
    private static string Humanise(string identifier)
    {
        string tail = identifier.Contains('.') ? identifier[(identifier.LastIndexOf('.') + 1)..] : identifier;
        var sb = new StringBuilder(tail.Length + 8);
        for (int i = 0; i < tail.Length; i++)
        {
            char c = tail[i];
            if (i > 0 && char.IsUpper(c) && (!char.IsUpper(tail[i - 1]) || (i + 1 < tail.Length && char.IsLower(tail[i + 1]))))
                sb.Append(' ');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// %ProgramFiles%\WindowsApps is ACL'd against interactive users, so this
    /// succeeds only sometimes. When it fails we return null and the UI draws a
    /// deterministic monogram tile instead -- a consistent placeholder reads as a
    /// design decision; a broken image icon reads as a bug.
    /// </summary>
    private static string? TryFindLogo(string root)
    {
        try
        {
            string manifest = Path.Combine(root, "AppxManifest.xml");
            if (!File.Exists(manifest)) return null;

            using var reader = XmlReader.Create(manifest, new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,   // manifests are untrusted input
                XmlResolver = null,
                IgnoreComments = true,
                IgnoreWhitespace = true,
            });

            string? logo = null;
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.LocalName == "VisualElements")
                {
                    logo = reader.GetAttribute("Square44x44Logo")
                        ?? reader.GetAttribute("Square150x150Logo")
                        ?? reader.GetAttribute("Logo");
                    if (logo is not null) break;
                }
                else if (reader.LocalName == "Logo" && logo is null)
                {
                    logo = reader.ReadElementContentAsString();
                }
            }
            if (logo is null) return null;

            // Manifest logos are declared without their scale qualifier; the real
            // file on disk is name.scale-200.png and friends.
            string relative = logo.Replace('/', '\\');
            string dir = Path.GetDirectoryName(Path.Combine(root, relative)) ?? root;
            string stem = Path.GetFileNameWithoutExtension(relative);
            string ext = Path.GetExtension(relative);
            if (!Directory.Exists(dir)) return null;

            foreach (var candidate in new[]
                     {
                         $"{stem}.scale-200{ext}", $"{stem}.scale-150{ext}",
                         $"{stem}.targetsize-48{ext}", $"{stem}.scale-100{ext}", $"{stem}{ext}",
                     })
            {
                string p = Path.Combine(dir, candidate);
                if (File.Exists(p)) return p;
            }

            return Directory.EnumerateFiles(dir, stem + "*" + ext).FirstOrDefault();
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or XmlException)
        {
            return null;
        }
    }

    private static string ResolveAccountName(string sid)
    {
        try
        {
            var account = (NTAccount)new SecurityIdentifier(sid).Translate(typeof(NTAccount));
            string name = account.Value;
            int slash = name.IndexOf('\\');
            return slash >= 0 ? name[(slash + 1)..] : name;
        }
        catch { return sid; }
    }

    /// The current user's display name, resolved through the same path as the
    /// per-SID names so an app present in both sources merges under one label.
    private static string CurrentUserName()
    {
        try
        {
            var sid = WindowsIdentity.GetCurrent().User?.Value;
            return sid is not null ? ResolveAccountName(sid) : Environment.UserName;
        }
        catch { return Environment.UserName; }
    }

    /// Frameworks and runtimes register as ordinary packages but are not apps a
    /// person installed or would remove. They are a small, stable, well-known set,
    /// so a name-prefix filter keeps the list to recognisable applications without
    /// reading every manifest.
    private static readonly string[] FrameworkPrefixes =
    {
        "Microsoft.VCLibs",
        "Microsoft.NET.Native.Runtime",
        "Microsoft.NET.Native.Framework",
        "Microsoft.UI.Xaml",
        "Microsoft.WindowsAppRuntime",
        "Microsoft.WinAppRuntime",
        "Microsoft.DirectXRuntime",
        "Microsoft.Services.Store.Engagement",
        "Microsoft.Advertising",
        "Microsoft.VCRedist",
    };

    private static bool IsFrameworkName(string name)
    {
        foreach (var prefix in FrameworkPrefixes)
            if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private static int CompareVersions(string a, string b)
    {
        static long[] Parse(string s) => s.Split('.').Select(p => long.TryParse(p, out var v) ? v : 0).ToArray();
        var x = Parse(a); var y = Parse(b);
        for (int i = 0; i < Math.Max(x.Length, y.Length); i++)
        {
            long xi = i < x.Length ? x[i] : 0, yi = i < y.Length ? y[i] : 0;
            if (xi != yi) return xi.CompareTo(yi);
        }
        return 0;
    }
}

/// <summary>Parses "Name_Version_Arch__PublisherId" into its parts.</summary>
public readonly record struct PackageName(string Name, string Version, string Architecture, string PublisherId)
{
    public string FamilyName => $"{Name}_{PublisherId}";

    public static bool TryParse(string fullName, out PackageName result)
    {
        result = default;
        if (string.IsNullOrWhiteSpace(fullName)) return false;

        int dbl = fullName.LastIndexOf("__", StringComparison.Ordinal);
        if (dbl <= 0 || dbl + 2 >= fullName.Length) return false;

        string publisher = fullName[(dbl + 2)..];
        var head = fullName[..dbl].Split('_');
        if (head.Length < 3) return false;

        // Name may itself contain underscores; version and architecture are the
        // last two segments before the publisher separator.
        string arch = head[^1];
        string version = head[^2];
        string name = string.Join('_', head[..^2]);

        result = new PackageName(name, version, arch, publisher);
        return true;
    }
}

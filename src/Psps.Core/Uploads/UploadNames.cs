using Psps.Core.Ids;

namespace Psps.Core.Uploads;

/// <summary>The naming rule for provider-side upload temporaries, shared by Core and by adapters that must
/// recognise one (Dropbox's resume check). Defined once so the two can never drift apart.</summary>
public static class UploadNames
{
    /// <summary>The reserved leaf prefix every upload temporary carries: <c>.psps-upload-&lt;ulid&gt;-&lt;name&gt;</c>.
    /// <see cref="Paths.VirtualPath"/> refuses it, so no user file can ever be mistaken for one.</summary>
    public const string TempPrefix = ".psps-upload-";

    /// <summary>A fresh temporary leaf for <paramref name="name"/>.</summary>
    public static string NewTempName(string name) => $"{TempPrefix}{Ulid.NewString()}-{name}";
}

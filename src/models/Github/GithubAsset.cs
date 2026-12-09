// ReSharper disable InconsistentNaming

namespace Pannella.Models.Github;

public class Asset
{
    public string url {get; set;}
    public string name {get; set;}
    public string content_type {get; set;}
    public string browser_download_url {get; set;}
    // GitHub's own hash of the asset, formatted "sha256:<hex>". Absent on assets uploaded before GitHub added it.
    public string digest {get; set;}
}

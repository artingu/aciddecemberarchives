namespace aciddecemberarchives.Pages;

using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Google.Cloud.Firestore;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.ComponentModel.DataAnnotations;
using Google.Cloud.Storage.V1;
using Microsoft.AspNetCore.Authorization;


// allows for the submission of new songs
public class SongDetailsModel
{
    [Required]
    public int Id { get; set; }

    // Add property to hold the Firestore document id (not the numeric "id" field)
    public string DocumentId { get; set; } = string.Empty;

    [Required]
    public string Title { get; set; } = string.Empty;

    [Required]
    public string Artist { get; set; } = string.Empty;
    [Required]
    public DateTime PublishDate { get; set; } = DateTime.UtcNow;

    public string ImageLink { get; set; } = string.Empty;

    public string? ArtistLink { get; set; } = string.Empty;


    public string Tune { get; set; } = string.Empty;

    public string Html { get; set; } = string.Empty;

}
[Authorize]
public class SubmitModel : PageModel
{
    private readonly FirestoreDb _db;
    public SubmitModel(FirestoreDb db)
    {
        _db = db;
        SongDetails = new SongDetailsModel();
        BucketObjects = new List<Google.Apis.Storage.v1.Data.Object>();
    }

    // Bind the song details form
    [BindProperty(Name = "SongDetails")]
    public SongDetailsModel SongDetails { get; set; }

    // Property to hold the list of bucket objects
    public List<Google.Apis.Storage.v1.Data.Object> BucketObjects { get; set; }

    private async Task LoadBucketObjectsAsync()
    {
        // Initialize the StorageClient
        var storage = await StorageClient.CreateAsync();

        // Specify the bucket name and prefix
        string bucketName = "acid-december2012";
        string prefix = "2026/";

        // List the objects in the bucket
        var objects = storage.ListObjectsAsync(bucketName, prefix);

        // Initialize the list
        BucketObjects = new List<Google.Apis.Storage.v1.Data.Object>();

        await foreach (var storageObject in objects)
        {
            // Remove the prefix from the object name
            storageObject.Name = storageObject.Name.Replace(prefix, "");
            storageObject.MediaLink = storageObject.MediaLink.Replace(prefix, "");
            BucketObjects.Add(storageObject);

        }
    }

    public async Task OnGetAsync()
    {
        await LoadBucketObjectsAsync();
    }

    // Handler for the song details
    public async Task<IActionResult> OnPostSaveSongAsync()
    {
        if (!TryValidateModel(SongDetails, nameof(SongDetails)))
        {
            await LoadBucketObjectsAsync();
            return Page();
        }

        // Save song details to Firestore
        var newSong = new Dictionary<string, object>
        {
            {"title", SongDetails.Title},
            {"artist", SongDetails.Artist},
            {"publishdate", Timestamp.FromDateTime(SongDetails.PublishDate.ToUniversalTime())},
            {"imglink", SongDetails.ImageLink},
            {"artistlink", SongDetails.ArtistLink ?? string.Empty},
            {"tune", SongDetails.Tune},
            {"html", SongDetails.Html},
            {"id", SongDetails.Id}
        };

        var songsRef = _db.Collection("aciddecember");
        await songsRef.AddAsync(newSong);
        // show success message
        ViewData["SaveSuccess"] = "Song details saved successfully!";

        // After processing, reload the bucket objects
        await LoadBucketObjectsAsync();
        return Page();
    }
}
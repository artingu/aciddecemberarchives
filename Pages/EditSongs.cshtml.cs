namespace aciddecemberarchives.Pages;

using System.ComponentModel.DataAnnotations;
using System.Diagnostics;
using Google.Cloud.Firestore;
using Google.Cloud.Storage.V1;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.AspNetCore.Mvc.ModelBinding.Validation;
using System.ComponentModel;

[Authorize]
public class EditSongsModel : PageModel
{
    private readonly FirestoreDb _db;

    public EditSongsModel(FirestoreDb db)
    {
        _db = db;
    }

    [BindProperty]
    [ValidateNever]
    public EditSongInput Song { get; set; } = new();

    [BindProperty]
    public string EncodeSource { get; set; } = string.Empty;

    public List<SongRow> Songs { get; private set; } = new();

    public List<Google.Apis.Storage.v1.Data.Object> BucketObjects { get; private set; } = new();

    public async Task OnGetAsync(string? docId)
    {
        await LoadSongsAsync();
        await LoadBucketObjectsAsync();

        if (docId is null)
        {
            return;
        }

        var selectedSong = Songs.FirstOrDefault(song => song.DocumentId == docId);
        if (selectedSong is null)
        {
            ModelState.AddModelError(string.Empty, "The selected song could not be found.");
            return;
        }

        Song = new EditSongInput
        {
            DocumentId = selectedSong.DocumentId,
            PublishDate = selectedSong.PublishDateValue,
            Title = selectedSong.Title,
            Artist = selectedSong.Artist,
            ImageLink = selectedSong.ImageLink,
            ArtistLink = selectedSong.ArtistLink,
            Tune = selectedSong.Tune
        };
    }

    public async Task<IActionResult> OnPostAsync()
    {
        if (string.IsNullOrWhiteSpace(Song.DocumentId))
        {
            ModelState.AddModelError(string.Empty, "Missing document id for update.");
        }

        if (!TryValidateModel(Song, nameof(Song)))
        {
            await LoadSongsAsync();
            await LoadBucketObjectsAsync();
            return Page();
        }

        var updates = new Dictionary<string, object>
        {
            ["title"] = Song.Title,
            ["artist"] = Song.Artist,
            ["publishdate"] = Timestamp.FromDateTime(Song.PublishDate.ToUniversalTime()),
            ["imglink"] = Song.ImageLink,
            ["artistlink"] = Song.ArtistLink ?? string.Empty,
            ["tune"] = Song.Tune
        };

        await _db.Collection("aciddecember").Document(Song.DocumentId).UpdateAsync(updates);
        TempData["SaveSuccess"] = "Song updated successfully!";
        return RedirectToPage("/EditSongs", new { docId = Song.DocumentId });
    }

    public async Task<IActionResult> OnPostEncodeMp3Async()
    {
        await LoadBucketObjectsAsync();
        if (!BucketObjects.Any(file => file.Name == EncodeSource))
        {
            ViewData["EncodeError"] = "Select a file from the 2026 bucket.";
            await LoadSongsAsync();
            return Page();
        }

        var outputName = Path.ChangeExtension(EncodeSource, null) + "-encoded.mp3";
        if (BucketObjects.Any(file => file.Name == outputName))
        {
            ViewData["EncodeError"] = $"The encoded file already exists: {outputName}";
            await LoadSongsAsync();
            return Page();
        }

        try
        {
            await EncodeAndUploadAsync(EncodeSource, outputName);
        }
        catch (Mp3EncodingException ex)
        {
            ViewData["EncodeError"] = ex.Message;
            await LoadSongsAsync();
            return Page();
        }

        TempData["EncodeSuccess"] = $"Encoded file saved to the 2026 bucket as {outputName}.";
        return RedirectToPage("/EditSongs");
    }

    private async Task LoadSongsAsync()
    {
        var snapshot = await _db.Collection("aciddecember").GetSnapshotAsync();
        Songs = snapshot.Documents
            .Select(document =>
            {
                var song = document.ConvertTo<AcidDec.Models.Song>();
                return new SongRow
                {
                    DocumentId = document.Id,
                    Id = song.Id,
                    PublishDateValue = song.Publishdate?.ToDateTime() ?? DateTime.UtcNow,
                    PublishDate = song.Publishdate?.ToDateTime().ToString("yyyy-MM-dd") ?? string.Empty,
                    Title = song.Title ?? string.Empty,
                    Artist = song.Artist ?? string.Empty,
                    ImageLink = song.ImageLink ?? string.Empty,
                    ArtistLink = song.Artistlink ?? string.Empty,
                    Tune = song.Tune ?? string.Empty
                };
            })
            .OrderBy(song => song.Id ?? 0)
            .ToList();
    }

    private async Task LoadBucketObjectsAsync()
    {
        var storage = await StorageClient.CreateAsync();
        const string bucketName = "acid-december2012";
        const string prefix = "2026/";
        var objects = storage.ListObjectsAsync(bucketName, prefix);

        BucketObjects = new List<Google.Apis.Storage.v1.Data.Object>();
        await foreach (var storageObject in objects)
        {
            storageObject.Name = storageObject.Name.Replace(prefix, "");
            BucketObjects.Add(storageObject);
        }
    }

    private async Task EncodeAndUploadAsync(string sourceName, string outputName)
    {
        const string bucketName = "acid-december2012";
        const string prefix = "2026/";
        var storage = await StorageClient.CreateAsync();
        var workingDirectory = Path.Combine(Path.GetTempPath(), $"acid-mp3-{Guid.NewGuid():N}");
        Directory.CreateDirectory(workingDirectory);

        try
        {
            var inputPath = Path.Combine(workingDirectory, "input");
            var outputPath = Path.Combine(workingDirectory, "output.mp3");
            await using (var input = System.IO.File.Create(inputPath))
            {
                await storage.DownloadObjectAsync(bucketName, prefix + sourceName, input);
            }

            var startInfo = new ProcessStartInfo("ffmpeg")
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            startInfo.ArgumentList.Add("-nostdin");
            startInfo.ArgumentList.Add("-hide_banner");
            startInfo.ArgumentList.Add("-loglevel");
            startInfo.ArgumentList.Add("error");
            startInfo.ArgumentList.Add("-n");
            startInfo.ArgumentList.Add("-i");
            startInfo.ArgumentList.Add(inputPath);
            startInfo.ArgumentList.Add("-map");
            startInfo.ArgumentList.Add("0:a:0");
            startInfo.ArgumentList.Add("-vn");
            startInfo.ArgumentList.Add("-codec:a");
            startInfo.ArgumentList.Add("libmp3lame");
            startInfo.ArgumentList.Add("-b:a");
            startInfo.ArgumentList.Add("192k");
            startInfo.ArgumentList.Add("-map_metadata");
            startInfo.ArgumentList.Add("0");
            startInfo.ArgumentList.Add(outputPath);

            using var process = new Process { StartInfo = startInfo };
            try
            {
                process.Start();
            }
            catch (Win32Exception ex)
            {
                throw new Mp3EncodingException(
                    "FFmpeg is unavailable. Install FFmpeg on the application host and try again.", ex);
            }

            var errorOutput = process.StandardError.ReadToEndAsync();
            await process.WaitForExitAsync();
            var error = await errorOutput;
            if (process.ExitCode != 0)
            {
                throw new Mp3EncodingException($"FFmpeg could not encode the selected file: {error}");
            }

            await using var encodedFile = System.IO.File.OpenRead(outputPath);
            await storage.UploadObjectAsync(bucketName, prefix + outputName, "audio/mpeg", encodedFile);
        }
        finally
        {
            Directory.Delete(workingDirectory, recursive: true);
        }
    }

    private sealed class Mp3EncodingException : Exception
    {
        public Mp3EncodingException(string message) : base(message) { }
        public Mp3EncodingException(string message, Exception innerException) : base(message, innerException) { }
    }
}

public class EditSongInput
{
    [Required]
    public string DocumentId { get; set; } = string.Empty;

    [Required]
    public string Title { get; set; } = string.Empty;

    [Required]
    public string Artist { get; set; } = string.Empty;

    [Required]
    public DateTime PublishDate { get; set; }

    public string ImageLink { get; set; } = string.Empty;

    public string? ArtistLink { get; set; }

    public string Tune { get; set; } = string.Empty;
}

public class SongRow
{
    public string DocumentId { get; set; } = string.Empty;
    public long? Id { get; set; }
    public DateTime PublishDateValue { get; set; }
    public string PublishDate { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public string Artist { get; set; } = string.Empty;
    public string ImageLink { get; set; } = string.Empty;
    public string ArtistLink { get; set; } = string.Empty;
    public string Tune { get; set; } = string.Empty;
}

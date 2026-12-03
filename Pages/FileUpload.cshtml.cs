namespace aciddecemberarchives.Pages;
using System;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Extensions.Logging;
using Google.Cloud.Firestore;
using AcidDec.Models;
using Google.Cloud.Storage.V1;
using System.Collections.Generic;
using System.Threading.Tasks;
using Newtonsoft.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.Authorization;

[Authorize]
public class FileUploadModel : PageModel
{
    [BindProperty]
    public new IFormFile? File { get; set; }
    private readonly ILogger<FileUploadModel> _logger;




    public FileUploadModel(ILogger<FileUploadModel> logger)
    {
        _logger = logger;
        BucketObjects = new List<Google.Apis.Storage.v1.Data.Object>();
        // FileUpload = new FileUploadModel(); // Removed incorrect instantiation
    }


    // Property to hold the list of bucket objects
    public List<Google.Apis.Storage.v1.Data.Object> BucketObjects { get; set; }

    private async Task LoadBucketObjectsAsync()
    {
        // Initialize the StorageClient
        var storage = await StorageClient.CreateAsync();

        // Specify the bucket name and prefix
        string bucketName = "acid-december2012";
        string prefix = "2024/";

        // List the objects in the bucket
        var objects = storage.ListObjectsAsync(bucketName, prefix);

        // Initialize the list
        BucketObjects = new List<Google.Apis.Storage.v1.Data.Object>();

        await foreach (var storageObject in objects)
        {
            // Remove the prefix from the object name
            storageObject.Name = storageObject.Name.Replace(prefix, "");
            BucketObjects.Add(storageObject);
        }
    }
    public async Task OnGetAsync()
    {
        await LoadBucketObjectsAsync();
    }

    // Handler for the file upload form
    public async Task<IActionResult> OnPostUploadFileAsync()
    {
        var file = File;
        if (file is null || file.Length == 0)
        {
            ModelState.AddModelError(nameof(File), "Choose a non-empty file to upload.");
            return Page();
        }

        string bucketName = "acid-december2012";
        string objectName = $"2024/{file.FileName}";

        try
        {
            using var stream = file.OpenReadStream();
            var storage = await StorageClient.CreateAsync();
            await storage.UploadObjectAsync(bucketName, objectName, null, stream);
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "Failed to upload file {FileName} ({FileLength} bytes) to bucket {BucketName}. Request {RequestId}",
                file.FileName,
                file.Length,
                bucketName,
                HttpContext.TraceIdentifier);

            ViewData["UploadError"] = "The file could not be uploaded. Please try again.";
            return Page();
        }

        ViewData["UploadSuccess"] = "File uploaded successfully!";

        try
        {
            await LoadBucketObjectsAsync();
        }
        catch (Exception ex)
        {
            _logger.LogError(
                ex,
                "File {FileName} was uploaded, but the bucket listing could not be refreshed. Request {RequestId}",
                file.FileName,
                HttpContext.TraceIdentifier);

            ViewData["UploadError"] = "The file was uploaded, but the file list could not be refreshed.";
        }

        return Page();
    }

}
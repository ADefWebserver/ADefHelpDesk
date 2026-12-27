// by Michael Washington
//
// Permission is hereby granted, free of charge, to any person obtaining a copy of this software and associated 
// documentation files (the "Software"), to deal in the Software without restriction, including without limitation 
// the rights to use, copy, modify, merge, publish, distribute, sublicense, and/or sell copies of the Software, and 
// to permit persons to whom the Software is furnished to do so, subject to the following conditions:
//
// The above copyright notice and this permission notice shall be included in all copies or substantial portions 
// of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND, EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED 
// TO THE WARRANTIES OF MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND NONINFRINGEMENT. IN NO EVENT SHALL 
// THE AUTHORS OR COPYRIGHT HOLDERS BE LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION OF 
// CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION WITH THE SOFTWARE OR THE USE OR OTHER 
// DEALINGS IN THE SOFTWARE.
//
//

using ADefHelpDeskWebApp.Classes;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using AdefHelpDeskBase.Models.DataContext;
using Azure.Storage.Blobs;
using Azure.Storage.Blobs.Models;

/// <summary>Who is asking for an attachment. Decides whether hidden comments' files may be returned.</summary>
public enum FileCaller
{
    /// <summary>Someone holding only a ticket link (id and password). Visible comments only.</summary>
    TicketLink,
    /// <summary>A staff member on the ticket page, checked by the caller.</summary>
    Staff,
    /// <summary>An API account with the GetFile permission.</summary>
    Api
}

public static class FileUtility
{
    public const string FilesContainerName = "adefhelpdesk-files";
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, bool> _privateContainers = new();

    #region public static BlobContainerClient GetFilesContainer(string storageConnectionString)
    /// <summary>
    /// The one place that opens the attachment container. The container is private:
    /// it is created without public access, and an existing container has public
    /// access removed once per application start.
    /// </summary>
    public static BlobContainerClient GetFilesContainer(string storageConnectionString)
    {
        BlobServiceClient blobServiceClient = new BlobServiceClient(storageConnectionString);
        BlobContainerClient blobContainerClient = blobServiceClient.GetBlobContainerClient(FilesContainerName);

        if (!_privateContainers.ContainsKey(blobContainerClient.Uri.AbsoluteUri))
        {
            blobContainerClient.CreateIfNotExists(PublicAccessType.None);
            blobContainerClient.SetAccessPolicy(PublicAccessType.None);
            _privateContainers[blobContainerClient.Uri.AbsoluteUri] = true;
        }

        return blobContainerClient;
    }
    #endregion

    #region public static async Task MakeFilesContainerPrivateAsync(string DefaultConnection, CancellationToken ct = default)
    /// <summary>
    /// Versions before 6 created the attachment container with public access. This removes it now,
    /// instead of when the first file is opened. It does nothing when attachments are not kept in
    /// Azure Storage or there is no container yet, and throws when the access could not be changed.
    /// </summary>
    public static async Task MakeFilesContainerPrivateAsync(string DefaultConnection, System.Threading.CancellationToken ct = default)
    {
        // Not GeneralSettings: that class answers a database error with empty settings, and the check would be skipped
        string storageFileType = await SettingsTable.GetAsync(DefaultConnection, "StorageFileType", ct);
        string storageConnection = await SettingsTable.GetAsync(DefaultConnection, "AzureStorageConnection", ct);

        if (storageFileType != "AzureStorage" || string.IsNullOrWhiteSpace(storageConnection))
        {
            return;
        }

        // Someone is waiting for the answer: do not retry for minutes
        var options = new BlobClientOptions();
        options.Retry.MaxRetries = 2;
        options.Retry.NetworkTimeout = TimeSpan.FromSeconds(20);

        BlobContainerClient blobContainerClient =
            new BlobServiceClient(storageConnection, options).GetBlobContainerClient(FilesContainerName);

        if (await blobContainerClient.ExistsAsync(ct))
        {
            await blobContainerClient.SetAccessPolicyAsync(PublicAccessType.None, cancellationToken: ct);
        }
    }
    #endregion

    #region public static string ContainedPath(string rootFolder, string relativePath)
    /// <summary>
    /// Returns the full path of relativePath inside rootFolder, or null when the
    /// path is empty, rooted, or would leave the folder.
    /// </summary>
    public static string ContainedPath(string rootFolder, string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return null;
        }

        try
        {
            string root = Path.GetFullPath(rootFolder);
            if (!root.EndsWith(Path.DirectorySeparatorChar))
            {
                root += Path.DirectorySeparatorChar;
            }

            if (Path.IsPathRooted(relativePath))
            {
                return null;
            }

            string full = Path.GetFullPath(Path.Combine(root, relativePath));
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
    #endregion

    #region public static string UploadFile(IFormFile objFile, string strUploadedFileName, string ConnectionString)
    public static string UploadFile(IFormFile objFile, string strUploadedFileName, string ConnectionString)
    {
        GeneralSettings objGeneralSettings = new GeneralSettings(ConnectionString);

        if (objGeneralSettings.StorageFileType == "AzureStorage")
        {
            // Retrieve the connection string for use with the application. 
            string storageConnectionString = objGeneralSettings.AzureStorageConnection;

            BlobContainerClient blobContainerClient = GetFilesContainer(storageConnectionString);

            // Get a reference to the blob address, then upload the file to the blob.
            // Use the value of localFileName for the blob name.
            BlobClient blobClient = blobContainerClient.GetBlobClient(strUploadedFileName);

            // Delete file if it exists
            blobClient.DeleteIfExists();

            // Upload file
            using (var readStream = objFile.OpenReadStream())
            {
                blobClient.Upload(readStream, true);
            }
        }
        else
        {
            // Standard Files
            using (var readStream = objFile.OpenReadStream())
            {
                // Delete file if it exists
                if (System.IO.File.Exists(objGeneralSettings.FileUploadPath + @"\" + strUploadedFileName))
                {
                    System.IO.File.Delete(objGeneralSettings.FileUploadPath + @"\" + strUploadedFileName);
                }

                // Save file 
                using (FileStream fs = System.IO.File.Create(objGeneralSettings.FileUploadPath + @"\" + strUploadedFileName))
                {
                    objFile.CopyTo(fs);
                    fs.Flush();
                }
            }
        }

        return strUploadedFileName;
    } 
    #endregion
}

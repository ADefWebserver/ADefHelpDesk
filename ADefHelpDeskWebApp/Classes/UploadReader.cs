using System;
using System.IO;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Tewr.Blazor.FileReader;

namespace ADefHelpDeskWebApp.Classes
{
    /// <summary>Reads a file chosen on a ticket page into memory, never more than the limit.</summary>
    public static class UploadReader
    {
        public const long MaxBytes = 10 * 1024 * 1024;

        public static async Task<IFormFile> ReadAsync(IFileReference file)
        {
            var info = await file.ReadFileInfoAsync();

            if (!Utility.ValidateFileExtension(Path.GetExtension(info.Name)))
            {
                throw new InvalidOperationException(Utility.AllowedFilesMessage);
            }

            // The size comes from the browser and can be false, so it is checked again while reading
            if (info.Size > MaxBytes)
            {
                throw TooLarge();
            }

            await using var source = await file.OpenReadAsync();
            var content = await ReadLimitedAsync(source, MaxBytes);
            return new FormFile(content, 0, content.Length, info.Name, info.Name);
        }

        /// <summary>Copies the stream to memory and stops as soon as it is longer than the limit.</summary>
        public static async Task<MemoryStream> ReadLimitedAsync(Stream source, long maxBytes)
        {
            var content = new MemoryStream();
            var buffer = new byte[81920];
            int read;

            while ((read = await source.ReadAsync(buffer, 0, buffer.Length)) > 0)
            {
                if (content.Length + read > maxBytes)
                {
                    content.Dispose();
                    throw TooLarge();
                }

                content.Write(buffer, 0, read);
            }

            content.Position = 0;
            return content;
        }

        private static InvalidOperationException TooLarge() => new("The file is larger than 10 MB.");
    }
}

using System;
using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Http;

namespace EasyHMSAPI.Application.RequestModels.CommandRequestModels
{
    /// <summary>Set or replace a staff member's photo (JPEG, PNG or WebP, up to 5 MB).</summary>
    public class UploadHrEmployeePhotoRequestModel : HrStaffRecordCommand
    {
        public IFormFile? File { get; set; }
    }

    /// <summary>Remove a staff member's photo.</summary>
    public class RemoveHrEmployeePhotoRequestModel : HrStaffRecordCommand
    {
    }

    /// <summary>Keep a file on a staff record (PDF, JPEG, PNG or WebP, up to 10 MB).</summary>
    public class AddHrEmployeeDocumentRequestModel : HrStaffRecordCommand
    {
        public IFormFile? File { get; set; }

        [Required, MaxLength(40)]
        public string DocumentType { get; set; } = "OTHER";

        [MaxLength(200)]
        public string? Title { get; set; }
    }

    /// <summary>Remove a document from a staff record (kept in the history as deleted).</summary>
    public class RemoveHrEmployeeDocumentRequestModel : HrStaffRecordCommand
    {
        public Guid DocumentId { get; set; }
    }
}

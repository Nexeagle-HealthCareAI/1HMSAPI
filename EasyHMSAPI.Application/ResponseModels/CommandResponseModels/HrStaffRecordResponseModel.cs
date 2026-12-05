using System;
using System.Diagnostics.CodeAnalysis;

namespace EasyHMSAPI.Application.ResponseModels.CommandResponseModels
{
    [ExcludeFromCodeCoverage]
    public class HrStaffRecordResponseModel
    {
        public bool Success { get; set; }
        public string? Message { get; set; }
        /// <summary>Id of the record created or changed.</summary>
        public Guid? Id { get; set; }
        /// <summary>Link to an uploaded photo or document, when the change stored a file.</summary>
        public string? Url { get; set; }
        /// <summary>True when the caller lacked the permission at this hospital (the controller answers 403).</summary>
        public bool Forbidden { get; set; }
        /// <summary>True when the employee or record does not exist at this hospital (the controller answers 404).</summary>
        public bool NotFound { get; set; }
    }
}

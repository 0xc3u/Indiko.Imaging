namespace Indiko.Imaging;

/// <summary>Base of the library's exceptions.</summary>
public class ImagingException : Exception
{
    /// <summary>Create.</summary>
    public ImagingException()
    {
    }

    /// <summary>Create with a message.</summary>
    public ImagingException(string message)
        : base(message)
    {
    }

    /// <summary>Create with a message and cause.</summary>
    public ImagingException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>No known format matches the content.</summary>
public class UnknownImageFormatException : ImagingException
{
    /// <summary>Create.</summary>
    public UnknownImageFormatException()
        : base("The content does not match any known image format.")
    {
    }

    /// <summary>Create with a message.</summary>
    public UnknownImageFormatException(string message)
        : base(message)
    {
    }

    /// <summary>Create with a message and cause.</summary>
    public UnknownImageFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The content is recognised but malformed.</summary>
public class InvalidImageContentException : ImagingException
{
    /// <summary>Create.</summary>
    public InvalidImageContentException()
    {
    }

    /// <summary>Create with a message.</summary>
    public InvalidImageContentException(string message)
        : base(message)
    {
    }

    /// <summary>Create with a message and cause.</summary>
    public InvalidImageContentException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>The format is recognised, but this operation on it is not available.</summary>
public class ImageFormatNotSupportedException : ImagingException
{
    /// <summary>Create.</summary>
    public ImageFormatNotSupportedException()
    {
    }

    /// <summary>Create with a message.</summary>
    public ImageFormatNotSupportedException(string message)
        : base(message)
    {
    }

    /// <summary>Create with a message and cause.</summary>
    public ImageFormatNotSupportedException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

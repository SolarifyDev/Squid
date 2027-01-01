namespace Squid.Message.Models.Publishing;

/// <summary>Why a question about a package ended without an answer. A client shows a code it does not know as a failure without a reason.</summary>
public static class PackageAdviceResultCodes
{
    /// <summary>The assistant is off or was never tested, AI agents may not work in this space, or whoever asked may not ask any more.</summary>
    public const string NotAvailable = "not_available";

    /// <summary>The model is another one, or somewhere else, than the one the person agreed to send the package to. Nothing more was sent.</summary>
    public const string ProviderChanged = "provider_changed";

    /// <summary>The model's provider said no: the key, the name of the model, or a quota.</summary>
    public const string ModelRefused = "model_refused";

    public const string ModelUnreachable = "model_unreachable";

    public const string ModelTimedOut = "model_timed_out";

    public const string AnswerUnusable = "answer_unusable";

    /// <summary>The version was uploaded again with another file.</summary>
    public const string PackageChanged = "package_changed";

    public const string PackageUnreadable = "package_unreadable";

    /// <summary>What would be sent about a failed publish is not what the person was shown any more, or it is no longer the app's last publish. Nothing was sent.</summary>
    public const string TextChanged = "text_changed";

    /// <summary>A person cancelled it.</summary>
    public const string Cancelled = "cancelled";

    /// <summary>Squid failed on it in a way that asking again does not help, or several servers in a row stopped while they worked on it.</summary>
    public const string Stopped = "stopped";
}

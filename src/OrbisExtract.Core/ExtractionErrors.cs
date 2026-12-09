using System.Net.Http;
using OrbisExtract.Core.Recovery;
using OrbisExtract.Core.Remote;

namespace OrbisExtract.Core;

public enum ExtractionFailureKind
{
    /// <summary>Stopped by the user.</summary>
    Cancelled,
    /// <summary>Everything else finished; some existing files differ and need a decision.</summary>
    Conflicts,
    /// <summary>Temporary condition (network, provider disconnect, storage full). Resume later.</summary>
    Recoverable,
    /// <summary>Retrying will not help (invalid package, wrong passcode, source replaced).</summary>
    Permanent,
}

public sealed record ExtractionFailure(ExtractionFailureKind Kind, string Message, string Action);

/// <summary>Maps exceptions to a category and an actionable hint for the user.</summary>
public static class ExtractionErrors
{
    public static ExtractionFailure Classify(Exception exception)
    {
        var ex = exception is AggregateException { InnerExceptions.Count: 1 } aggregate ? aggregate.InnerExceptions[0] : exception;
        return ex switch
        {
            OperationCanceledException => new(ExtractionFailureKind.Cancelled, "Extração cancelada.",
                "Os arquivos concluídos foram mantidos; marque \"Retomar\" para continuar."),
            ExtractionConflictException conflict => new(ExtractionFailureKind.Conflicts, conflict.Message,
                "Marque \"Reparar arquivos divergentes\" para substituí-los, ou mova-os e retome."),
            InsufficientStorageException => new(ExtractionFailureKind.Recoverable, ex.Message,
                "Libere espaço no destino e retome a extração."),
            DestinationBusyException => new(ExtractionFailureKind.Recoverable, ex.Message,
                "Aguarde a outra extração terminar ou escolha outra pasta."),
            RemoteObjectChangedException => new(ExtractionFailureKind.Permanent, ex.Message,
                "O arquivo remoto mudou. Inicie uma nova extração em outra pasta."),
            RemoteSourceException { IsTransient: true } => new(ExtractionFailureKind.Recoverable, ex.Message,
                "Verifique a conexão e retome; o progresso foi salvo."),
            RemoteSourceException => new(ExtractionFailureKind.Permanent, ex.Message,
                "Verifique se o link é válido, autorizado e aceita requisições parciais (Range)."),
            HttpRequestException or TimeoutException => new(ExtractionFailureKind.Recoverable, ex.Message,
                "Verifique a conexão e retome; o progresso foi salvo."),
            PkgExtractionException => new(ExtractionFailureKind.Permanent, ex.Message,
                "Verifique o PKG e o destino."),
            IOException or UnauthorizedAccessException => new(ExtractionFailureKind.Recoverable, ex.Message,
                "O armazenamento ficou indisponível. Reconecte o provedor e retome."),
            _ => new(ExtractionFailureKind.Permanent, ex.Message, "Veja o log detalhado."),
        };
    }
}

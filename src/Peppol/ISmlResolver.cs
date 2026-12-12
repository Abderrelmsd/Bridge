namespace Bridge.Peppol;

/// <summary>Finds the SMP a Peppol participant is registered with, from the SML's DNS name for it.</summary>
public interface ISmlResolver
{
    /// <summary>The SMP's base address, or null when the name isn't registered.</summary>
    Task<string?> FindSmpAsync(string smlName, CancellationToken cancellationToken = default);
}

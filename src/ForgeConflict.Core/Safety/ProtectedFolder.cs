using System.IO;
using System.Security.AccessControl;
using System.Security.Principal;

namespace ForgeConflict.Core.Safety;

/// <summary>
/// Dossier ProgramData\ForgeConflict, reserve a SYSTEM et aux administrateurs.
/// Il contient un script lance en eleve au demarrage et l'etat de desinstallation :
/// un utilisateur standard qui creerait ce dossier d'avance pourrait les remplacer.
/// </summary>
public static class ProtectedFolder
{
    private static readonly SecurityIdentifier SystemSid = new(WellKnownSidType.LocalSystemSid, null);
    private static readonly SecurityIdentifier AdminsSid = new(WellKnownSidType.BuiltinAdministratorsSid, null);

    public static string Root => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "ForgeConflict");

    /// <summary>
    /// Renvoie le dossier (ou son sous-dossier) apres l'avoir cree ou verrouille.
    /// Leve <see cref="IOException"/> si la protection ne peut pas etre garantie.
    /// </summary>
    public static string Ensure(string? subFolder = null)
    {
        Harden(Root);
        if (subFolder is null) return Root;

        var sub = Path.Combine(Root, subFolder);
        Harden(sub);
        return sub;
    }

    private static void Harden(string path)
    {
        try
        {
            var info = new DirectoryInfo(path);

            if (!info.Exists) info.Create(Build(setOwner: true));

            info.Refresh();
            if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("point de reparation refuse");

            var owner = info.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            var ownerOk = owner is SecurityIdentifier sid && (sid == SystemSid || sid == AdminsSid);

            info.SetAccessControl(Build(setOwner: !ownerOk));

            owner = info.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
            if (owner is not SecurityIdentifier final || (final != SystemSid && final != AdminsSid))
                throw new IOException("proprietaire inattendu");

            // Fichiers deja presents : recrees (contenu garde, relu et valide ensuite) pour qu'ils n'heritent que des
            // droits du dossier verrouille. Un fichier depose par un autre compte pouvait garder des droits d'ecriture
            // explicites ; le supprimer ferait perdre un etat de desinstallation legitime entre deux redemarrages.
            foreach (var file in info.GetFiles())
            {
                // Lien déposé : retiré, jamais suivi. L'appli n'en crée aucun ici, quel que soit le propriétaire.
                if (file.Attributes.HasFlag(FileAttributes.ReparsePoint))
                {
                    // Lecture seule seulement si la suppression l'exige : changer les attributs peut viser la cible du lien.
                    try { file.Delete(); }
                    catch (UnauthorizedAccessException) { file.Attributes &= ~FileAttributes.ReadOnly; file.Delete(); }
                    continue;
                }
                var fo = file.GetAccessControl(AccessControlSections.Owner).GetOwner(typeof(SecurityIdentifier));
                if (fo is SecurityIdentifier f && (f == SystemSid || f == AdminsSid)) continue;
                var tmp = file.FullName + ".protege.tmp";
                File.WriteAllBytes(tmp, File.ReadAllBytes(file.FullName)); // nouveau fichier : droits du dossier
                file.Attributes = FileAttributes.Normal;
                File.Move(tmp, file.FullName, overwrite: true);            // remplacement d'un bloc, rien de perdu
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or InvalidOperationException
                                       or System.Security.SecurityException)
        {
            throw new IOException($"Le dossier {path} n'a pas pu etre protege : {ex.Message}", ex);
        }
        catch (IOException ex) when (ex.InnerException is null)
        {
            throw new IOException($"Le dossier {path} n'est pas sur (refuse) : {ex.Message}", ex);
        }
    }

    private static DirectorySecurity Build(bool setOwner)
    {
        var security = new DirectorySecurity();
        if (setOwner) security.SetOwner(AdminsSid);

        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);

        foreach (var sid in new[] { SystemSid, AdminsSid })
        {
            security.AddAccessRule(new FileSystemAccessRule(
                sid, FileSystemRights.FullControl,
                InheritanceFlags.ContainerInherit | InheritanceFlags.ObjectInherit,
                PropagationFlags.None, AccessControlType.Allow));
        }

        return security;
    }
}

using SwitchSaveAssistant.Core.Emulators;

internal static class NxGlDiagnostic
{
    internal static void Run(string[] args)
    {
        if (args.Length != 2) throw new ArgumentException("Uso: nxemu-cache-info <arquivo game_list.bin>");
        var snapshot = NxGlCacheReader.Read(args[1]);
        Console.WriteLine($"NXGL v6 | Idioma: {snapshot.Language} | Arquivos: {snapshot.Files.Count} | Programas: {snapshot.Files.Sum(f => f.Programs.Count)} | Adicionais: {snapshot.Files.Sum(f => f.AdditionalContent.Count)} | Diretorios: {snapshot.Directories.Count}");
        Console.WriteLine($"Bytes: {snapshot.ByteLength} | SHA256: {snapshot.Sha256}");
        Console.WriteLine("Arquivo | IsGame | Title ID | Nome | Tipo | Status ID/IDs/Nome/Icone/Versao | JPEG base (bytes/header) | JPEG update (bytes/header)");
        for (int i = 0; i < snapshot.Files.Count; i++)
        {
            var file = snapshot.Files[i];
            foreach (var p in file.Programs)
                Console.WriteLine($"{i} | {file.IsGame} | {p.TitleId:X16} | {Safe(p.Name)} | {p.Type} | {p.IdStatus}/{p.RelatedIdsStatus}/{p.TitleStatus}/{p.IconStatus}/{p.VersionStatus} | {p.Image.Length}/{p.HasBoundedBaseJpeg} | {p.UpdateImage.Length}/{p.HasBoundedUpdateJpeg}");
            foreach (var a in file.AdditionalContent)
                Console.WriteLine($"Adicional {i} | {a.TitleId:X16} | Tipo: {a.TitleType} | Conteudo: {a.ContentType} | Versao: {a.Version}");
        }
        Console.WriteLine("EOF exato. Cabecalhos JPEG nao comprovam decodificacao completa. Nenhum vinculo confirmado ou arquivo gravado.");
    }

    private static string Safe(string value) => new(value.Take(160).Select(c =>
        char.IsControl(c) || char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ? '?' : c).ToArray());
}

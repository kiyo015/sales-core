using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;

namespace SalesCore.Architecture.Tests;

/// <summary>コンパイル済みのコード(DLL)を、読み込まずにメタデータだけ読む。アーキテクチャテストの共通の部品。</summary>
internal static class AssemblyMetadata
{
    /// <summary>テストの出力先にある DLL を開いて読む。</summary>
    public static T Read<T>(string assemblyName, Func<MetadataReader, T> read)
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll"));
        using var pe = new PEReader(stream);
        return read(pe.GetMetadataReader());
    }

    /// <summary>呼び出し先(メソッド・プロパティ)を「型名.メンバー名」で並べる。</summary>
    public static List<string> MemberCalls(MetadataReader metadata) => metadata.MemberReferences
        .Select(metadata.GetMemberReference)
        .Select(member => $"{ParentTypeName(metadata, member.Parent)}.{metadata.GetString(member.Name)}")
        .Distinct()
        .ToList();

    /// <summary>
    /// 「型名.メンバー名」のメンバーを呼ぶ型(入れ子は一番外側の型)を並べる。メソッドの中身(IL)に、そのメンバーの番号(4バイト)が出てくるかを見る。
    /// たまたま同じ並びでも「呼んでいる」とするので、見逃す方には外れない。
    /// </summary>
    public static List<string> CallersOf(string assemblyName, string member)
    {
        using var stream = File.OpenRead(Path.Combine(AppContext.BaseDirectory, assemblyName + ".dll"));
        using var pe = new PEReader(stream);
        var metadata = pe.GetMetadataReader();
        var tokens = metadata.MemberReferences
            .Where(handle => $"{ParentTypeName(metadata, metadata.GetMemberReference(handle).Parent)}.{metadata.GetString(metadata.GetMemberReference(handle).Name)}" == member)
            .Select(handle => MetadataTokens.GetToken(handle))
            .Concat(metadata.MethodDefinitions // そのメンバーを定義している側のアセンブリの中からの呼び出し
                .Where(handle => $"{TypeName(metadata, metadata.GetMethodDefinition(handle).GetDeclaringType())}.{metadata.GetString(metadata.GetMethodDefinition(handle).Name)}" == member)
                .Select(handle => MetadataTokens.GetToken(handle)))
            .Select(BitConverter.GetBytes)
            .ToList();
        return metadata.MethodDefinitions
            .Select(metadata.GetMethodDefinition)
            .Where(method => method.RelativeVirtualAddress != 0)
            .Where(method => tokens.Any(token => pe.GetMethodBody(method.RelativeVirtualAddress).GetILBytes().AsSpan().IndexOf(token) >= 0))
            .Select(method => OutermostTypeName(metadata, method.GetDeclaringType()))
            .Distinct()
            .ToList();
    }

    // 非同期のメソッドやラムダの中身は、コンパイラが作る入れ子の型に入る
    private static string OutermostTypeName(MetadataReader metadata, TypeDefinitionHandle handle)
    {
        var type = metadata.GetTypeDefinition(handle);
        while (!type.GetDeclaringType().IsNil)
        {
            handle = type.GetDeclaringType();
            type = metadata.GetTypeDefinition(handle);
        }
        return TypeName(metadata, handle);
    }

    private static string TypeName(MetadataReader metadata, TypeDefinitionHandle handle)
    {
        var type = metadata.GetTypeDefinition(handle);
        var ns = metadata.GetString(type.Namespace);
        return ns.Length == 0 ? metadata.GetString(type.Name) : $"{ns}.{metadata.GetString(type.Name)}";
    }

    // ExecuteSqlRaw("...") などに渡した文字列は、DLL の「ユーザー文字列」領域に入る
    public static IEnumerable<string> UserStrings(MetadataReader metadata)
    {
        var handle = MetadataTokens.UserStringHandle(1);
        while (!handle.IsNil)
        {
            yield return metadata.GetUserString(handle);
            handle = metadata.GetNextHandle(handle);
        }
    }

    // 呼び出し先の型名。DbSet<T> のようなジェネリック型は、型引数を外した定義の名前にする
    public static string ParentTypeName(MetadataReader metadata, EntityHandle parent)
    {
        switch (parent.Kind)
        {
            case HandleKind.TypeReference:
                var reference = metadata.GetTypeReference((TypeReferenceHandle)parent);
                // 入れ子の型(Outer.Inner)は名前空間が空で、外側の型が ResolutionScope に入る。
                // そのままだと ".Inner" になり、名前空間での判定を素通りした(2026-10-22、PR #8 の AIレビューで発見)
                return reference.ResolutionScope.Kind == HandleKind.TypeReference
                    ? $"{ParentTypeName(metadata, (TypeReferenceHandle)reference.ResolutionScope)}+{metadata.GetString(reference.Name)}"
                    : $"{metadata.GetString(reference.Namespace)}.{metadata.GetString(reference.Name)}";
            case HandleKind.TypeSpecification:
                // ジェネリック型のインスタンス: 0x15(GENERICINST) 0x12/0x11(CLASS/VALUETYPE) <型の参照> …
                var blob = metadata.GetBlobReader(metadata.GetTypeSpecification((TypeSpecificationHandle)parent).Signature);
                return blob.ReadByte() == 0x15 && blob.ReadByte() is 0x12 or 0x11
                    ? ParentTypeName(metadata, blob.ReadTypeHandle())
                    : "";
            default:
                return "";
        }
    }
}

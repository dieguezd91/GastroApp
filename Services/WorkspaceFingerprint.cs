using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using GastroApp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata;

namespace GastroApp.Services;

/// <summary>
/// Hashes the stored content of a workspace entity and its owned children. The hashed members come from the EF model,
/// so a newly mapped column is covered without touching this class. Generated keys and tenant markers are left out.
/// </summary>
internal sealed class WorkspaceFingerprint(IModel model)
{
    private static readonly string[] TenantProperties = [nameof(IBranchScoped.BusinessId), nameof(IBranchScoped.BranchId)];

    private readonly ConcurrentDictionary<Type, Delegate> _writers = new();

    public UInt128 Compute<T>(T entity, FingerprintBuffer buffer) where T : class
    {
        buffer.Reset();
        WriterFor<T>()(entity, buffer);
        return buffer.Hash();
    }

    /// <summary>Collections deleted together with their parent; other navigations are separate records.</summary>
    public static IEnumerable<INavigation> OwnedCollections(IEntityType entityType) => entityType.GetNavigations()
        .Where(n => n.IsCollection && n.ForeignKey.DeleteBehavior == DeleteBehavior.Cascade);

    private Action<T, FingerprintBuffer> WriterFor<T>() where T : class =>
        (Action<T, FingerprintBuffer>)_writers.GetOrAdd(typeof(T), _ => BuildWriter<T>());

    // Compiled once per type: this runs over the whole workspace on every save, so reflection or boxing would show.
    private Action<T, FingerprintBuffer> BuildWriter<T>() where T : class
    {
        var entityType = model.FindEntityType(typeof(T))
            ?? throw new InvalidOperationException($"{typeof(T).Name} no está mapeada.");
        var entity = Expression.Parameter(typeof(T));
        var buffer = Expression.Parameter(typeof(FingerprintBuffer));
        var body = new List<Expression>();

        foreach (var property in entityType.GetProperties())
        {
            if (property.IsPrimaryKey() || property.PropertyInfo == null || TenantProperties.Contains(property.Name))
            {
                continue;
            }

            body.Add(WriteValue(buffer, Expression.Property(entity, property.PropertyInfo)));
        }

        foreach (var collection in OwnedCollections(entityType))
        {
            var writeChildren = typeof(WorkspaceFingerprint)
                .GetMethod(nameof(WriteChildren), BindingFlags.Instance | BindingFlags.NonPublic)!
                .MakeGenericMethod(collection.TargetEntityType.ClrType);
            body.Add(Expression.Call(Expression.Constant(this), writeChildren,
                Expression.Property(entity, collection.PropertyInfo!), buffer));
        }

        return Expression.Lambda<Action<T, FingerprintBuffer>>(Expression.Block(body), entity, buffer).Compile();
    }

    private static Expression WriteValue(ParameterExpression buffer, Expression value)
    {
        if (Nullable.GetUnderlyingType(value.Type) != null)
        {
            return Expression.IfThenElse(
                Expression.Property(value, nameof(Nullable<int>.HasValue)),
                Expression.Block(
                    WriteValue(buffer, Expression.Constant(true)),
                    WriteValue(buffer, Expression.Property(value, nameof(Nullable<int>.Value)))),
                WriteValue(buffer, Expression.Constant(false)));
        }

        if (value.Type.IsEnum)
        {
            value = Expression.Convert(value, typeof(int));
        }

        var write = typeof(FingerprintBuffer).GetMethod(nameof(FingerprintBuffer.Write), [value.Type])
            ?? throw new NotSupportedException($"No se puede comparar una columna de tipo {value.Type.Name}.");
        return Expression.Call(buffer, write, value);
    }

    private void WriteChildren<TChild>(List<TChild>? children, FingerprintBuffer buffer) where TChild : class
    {
        buffer.Write(children?.Count ?? -1);
        if (children == null)
        {
            return;
        }

        var write = WriterFor<TChild>();
        foreach (var child in children)
        {
            write(child, buffer);
        }
    }
}

/// <summary>Reusable buffer that serializes values unambiguously before hashing them.</summary>
internal sealed class FingerprintBuffer
{
    private readonly ArrayBufferWriter<byte> _bytes = new(1024);

    public void Reset() => _bytes.ResetWrittenCount();

    public UInt128 Hash()
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(_bytes.WrittenSpan, hash);
        return BinaryPrimitives.ReadUInt128LittleEndian(hash);
    }

    public void Write(bool value) => Write(value ? 1 : 0);

    public void Write(int value)
    {
        BinaryPrimitives.WriteInt32LittleEndian(_bytes.GetSpan(sizeof(int)), value);
        _bytes.Advance(sizeof(int));
    }

    public void Write(long value)
    {
        BinaryPrimitives.WriteInt64LittleEndian(_bytes.GetSpan(sizeof(long)), value);
        _bytes.Advance(sizeof(long));
    }

    public void Write(decimal value)
    {
        Span<int> bits = stackalloc int[4];
        decimal.GetBits(value, bits);
        _bytes.Write(MemoryMarshal.AsBytes(bits));
    }

    public void Write(DateTime value) => Write(value.ToBinary());

    public void Write(DateOnly value) => Write(value.DayNumber);

    public void Write(Guid value)
    {
        value.TryWriteBytes(_bytes.GetSpan(16));
        _bytes.Advance(16);
    }

    public void Write(string? value)
    {
        Write(value?.Length ?? -1);
        _bytes.Write(MemoryMarshal.AsBytes(value.AsSpan()));
    }
}

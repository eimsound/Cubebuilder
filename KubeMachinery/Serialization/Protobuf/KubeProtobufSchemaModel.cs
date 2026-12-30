namespace KubeMachinery.Serialization;

internal enum ProtoFieldKind : byte
{
    String = 0,
    Bytes = 1,
    Bool = 2,
    Int32 = 3,
    Int64 = 4,
    Double = 5,
    Message = 6,
    MapStringString = 7,
    MapStringBytes = 8,
    MapStringMessage = 9,
}

[Flags]
internal enum ProtoFieldFlags : byte
{
    None = 0,
    Repeated = 1 << 0,
    Inline = 1 << 1,
    IsPointer = 1 << 2,
    OmitEmpty = 1 << 3,
    OmitZero = 1 << 4,
}

internal enum ProtoSpecialKind : byte
{
    None = 0,
    Time = 1,
    MicroTime = 2,
    Duration = 3,
    Quantity = 4,
    IntOrString = 5,
    FieldsV1 = 6,
    RawExtension = 7,
    StringListWrapper = 8,
    ApiExtensionsJson = 9,
    JsonSchemaPropsOrBool = 10,
    JsonSchemaPropsOrArray = 11,
    JsonSchemaPropsOrStringArray = 12,
}

internal readonly record struct ProtoFieldDef(
    ushort Number,
    ProtoFieldKind Kind,
    ProtoFieldFlags Flags,
    ushort TargetMessageId,
    string JsonName)
{
    public bool IsRepeated => (Flags & ProtoFieldFlags.Repeated) != 0;
    public bool IsInline => (Flags & ProtoFieldFlags.Inline) != 0;
    public bool IsPointer => (Flags & ProtoFieldFlags.IsPointer) != 0;
    public bool OmitEmpty => (Flags & ProtoFieldFlags.OmitEmpty) != 0;
    public bool OmitZero => (Flags & ProtoFieldFlags.OmitZero) != 0;
    public bool IsMap => Kind is ProtoFieldKind.MapStringString or ProtoFieldKind.MapStringBytes or ProtoFieldKind.MapStringMessage;
}

internal readonly record struct ProtoMessageDef(
    int FieldStart,
    ushort FieldCount,
    ProtoSpecialKind Special)
{
    public ReadOnlySpan<ProtoFieldDef> GetFields() =>
        KubeProtobufSchema.Fields.AsSpan(FieldStart, FieldCount);

    public int FindFieldIndexByNumber(uint fieldNumber)
    {
        var fields = GetFields();
        var lo = 0;
        var hi = fields.Length - 1;
        while (lo <= hi)
        {
            var mid = lo + ((hi - lo) >> 1);
            var num = fields[mid].Number;
            if (num == fieldNumber)
            {
                return mid;
            }

            if (num < fieldNumber)
            {
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return -1;
    }

    public bool ContainsJsonProperty(string propertyName)
    {
        var fields = GetFields();
        for (var i = 0; i < fields.Length; i++)
        {
            ref readonly var field = ref fields[i];
            if (field.IsInline)
            {
                if (KubeProtobufSchema.Messages[field.TargetMessageId].ContainsJsonProperty(propertyName))
                {
                    return true;
                }
            }
            else if (string.Equals(field.JsonName, propertyName, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

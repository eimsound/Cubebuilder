using System.Collections;
using System.Globalization;
using Cubebuilder.Core.Model;
using Scriban.Runtime;

namespace Cubebuilder.Core.Machinery;

public sealed partial class ScaffoldEngine
{
    private sealed class ScriptValueConverter
    {
        private readonly HashSet<object> _ancestors = new(ReferenceEqualityComparer.Instance);

        public void CopyDictionaryToScriptObject(IEnumerable<KeyValuePair<string, object?>> source, ScriptObject target)
        {
            var pendingAliases = new List<(string Key, object? Value)>();
            foreach (var (key, value) in source)
            {
                var converted = ConvertToScriptValue(value);
                target[key] = converted;

                var snakeKey = ToSnakeCase(key);
                if (!string.Equals(snakeKey, key, StringComparison.Ordinal))
                {
                    pendingAliases.Add((snakeKey, converted));
                }
            }

            foreach (var (snakeKey, value) in pendingAliases)
            {
                if (!target.ContainsKey(snakeKey))
                {
                    target[snakeKey] = value;
                }
            }
        }

        public object? ConvertToScriptValue(object? value)
        {
            if (value is not IEnumerable || value is string)
            {
                return ConvertValue(value);
            }

            if (!_ancestors.Add(value))
            {
                throw new NotSupportedException("Cyclic template collections cannot be projected into Scriban.");
            }

            try
            {
                return ConvertValue(value);
            }
            finally
            {
                _ancestors.Remove(value);
            }
        }

        private object? ConvertValue(object? value) => value switch
        {
            null => null,
            string or bool or char or byte or sbyte or short or ushort or int or uint or long or ulong or float or double or decimal => value,
            DateTime date => new ScriptDate(date, date.ToString("O", CultureInfo.InvariantCulture)),
            DateTimeOffset date => new ScriptDate(date.DateTime, date.ToString("O", CultureInfo.InvariantCulture)),
            DateOnly date => date.ToString("O", CultureInfo.InvariantCulture),
            TimeOnly time => time.ToString("O", CultureInfo.InvariantCulture),
            TimeSpan duration => duration.ToString("c", CultureInfo.InvariantCulture),
            Guid id => id.ToString("D"),
            Uri uri => uri.ToString(),
            ScriptObject obj => ConvertDictionaryToScriptObject(obj),
            ScriptArray array => ConvertEnumerableToScriptArray(array),
            IScriptCustomFunction => value,
            Resource res => ConvertDictionaryToScriptObject(TemplateBase.BuildResourceVariables(res)),
            Gvk gvk => ConvertDictionaryToScriptObject(TemplateBase.BuildGvkVariables(gvk)),
            ResourceApi api => ConvertDictionaryToScriptObject(TemplateBase.BuildResourceApiVariables(api)),
            ResourceWebhooks webhooks => ConvertDictionaryToScriptObject(TemplateBase.BuildResourceWebhooksVariables(webhooks)),
            ResourceControllers controllers => ConvertDictionaryToScriptObject(TemplateBase.BuildResourceControllersVariables(controllers)),
            ControllerEntry entry => ConvertDictionaryToScriptObject(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["Name"] = entry.Name,
                ["name"] = entry.Name
            }),
            IEnumerable<KeyValuePair<string, object?>> map => ConvertDictionaryToScriptObject(map),
            IEnumerable<KeyValuePair<string, string>> strMap => ConvertDictionaryToScriptObject(
                strMap.Select(static pair => KeyValuePair.Create<string, object?>(pair.Key, pair.Value))),
            IDictionary dict => ConvertDictionaryToScriptObject(DictionaryEntries(dict)),
            IEnumerable seq => ConvertEnumerableToScriptArray(seq),
            Delegate del => WrapCustomFunction("<inline>", del),
            _ => throw new NotSupportedException(
                $"Unsupported template value of CLR type '{value.GetType().FullName}'. " +
                "Arbitrary CLR objects cannot be passed to Scriban in Native AOT mode; project values into dictionaries, ScriptObject/ScriptArray, or supported scalar/model types instead.")
        };

        private ScriptObject ConvertDictionaryToScriptObject(IEnumerable<KeyValuePair<string, object?>> source)
        {
            var obj = new ScriptObject();
            CopyDictionaryToScriptObject(source, obj);
            return obj;
        }

        private sealed class ScriptDate : ScriptObject
        {
            private readonly string _iso;

            public ScriptDate(DateTime date, string iso)
            {
                _iso = iso;
                this["year"] = date.Year;
                this["month"] = date.Month;
                this["day"] = date.Day;
                this["hour"] = date.Hour;
                this["minute"] = date.Minute;
                this["second"] = date.Second;
                this["iso"] = iso;
            }

            public override string ToString(string? format, IFormatProvider? formatProvider) => _iso;
        }

        private static IEnumerable<KeyValuePair<string, object?>> DictionaryEntries(IDictionary source)
        {
            foreach (DictionaryEntry entry in source)
            {
                if (entry.Key is not null)
                {
                    yield return new(entry.Key.ToString() ?? string.Empty, entry.Value);
                }
            }
        }

        private ScriptArray ConvertEnumerableToScriptArray(IEnumerable sequence)
        {
            var arr = new ScriptArray();
            foreach (var item in sequence)
            {
                arr.Add(ConvertToScriptValue(item));
            }

            return arr;
        }
    }
}

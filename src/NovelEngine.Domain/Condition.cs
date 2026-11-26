namespace NovelEngine.Domain;

public abstract record Condition
{
    public abstract bool Evaluate(IReadOnlyDictionary<Guid, VariableValue> variables);
}

public enum ComparisonOperator
{
    Equal,
    NotEqual,
    LessThan,
    LessThanOrEqual,
    GreaterThan,
    GreaterThanOrEqual
}

public sealed record CompareCondition(Guid VariableId, ComparisonOperator Operator, VariableValue Value) : Condition
{
    public bool IsOperatorSupported() => Value switch
    {
        VariableValue.Number => Enum.IsDefined(Operator),
        VariableValue.Flag => Operator is ComparisonOperator.Equal or ComparisonOperator.NotEqual,
        _ => false
    };

    public override bool Evaluate(IReadOnlyDictionary<Guid, VariableValue> variables)
    {
        if (!variables.TryGetValue(VariableId, out var actual))
        {
            throw new InvalidOperationException($"Переменная {VariableId:D} отсутствует.");
        }

        if (actual.GetType() != Value.GetType())
        {
            throw new InvalidOperationException($"У переменной {VariableId:D} неверный тип для сравнения.");
        }

        if (!IsOperatorSupported())
        {
            throw new InvalidOperationException($"Операция сравнения недопустима для переменной {VariableId:D}.");
        }

        return Operator switch
        {
            ComparisonOperator.Equal => actual == Value,
            ComparisonOperator.NotEqual => actual != Value,
            ComparisonOperator.LessThan => ((VariableValue.Number)actual).Value < ((VariableValue.Number)Value).Value,
            ComparisonOperator.LessThanOrEqual => ((VariableValue.Number)actual).Value <= ((VariableValue.Number)Value).Value,
            ComparisonOperator.GreaterThan => ((VariableValue.Number)actual).Value > ((VariableValue.Number)Value).Value,
            ComparisonOperator.GreaterThanOrEqual => ((VariableValue.Number)actual).Value >= ((VariableValue.Number)Value).Value,
            _ => throw new InvalidOperationException("Неизвестная операция сравнения.")
        };
    }
}

public sealed record AllCondition(IReadOnlyList<Condition> Conditions) : Condition
{
    public override bool Evaluate(IReadOnlyDictionary<Guid, VariableValue> variables) =>
        Conditions.All(condition => condition.Evaluate(variables));
}

public sealed record AnyCondition(IReadOnlyList<Condition> Conditions) : Condition
{
    public override bool Evaluate(IReadOnlyDictionary<Guid, VariableValue> variables) =>
        Conditions.Any(condition => condition.Evaluate(variables));
}

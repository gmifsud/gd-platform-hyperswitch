using System.Data.Common;
using Hyperswitch.Application;
using Hyperswitch.Application.Ports;
using Hyperswitch.Domain;
using Npgsql;
using NpgsqlTypes;

namespace Hyperswitch.Infrastructure.Postgres;

/// <summary>
/// Reads and writes the Rust router's own payment tables, so a payment taken here is an ordinary one to reports and exports.
/// Each update names the statuses it expects to replace. That check, not the Redis lock, is what stops two requests
/// from acting on the same payment.
/// </summary>
public sealed class PaymentStore(NpgsqlDataSource database, MerchantEventWriter events) : IPaymentStore
{
    /// <summary>What the Rust router writes in updated_by for this storage mode.</summary>
    private const string StorageScheme = "postgres_only";

    private const string InsertOwnership = "insert into dotnet.payment_ownership (merchant_id, payment_id) values ($1, $2)";

    private const string InsertIntent = """
        insert into payment_intent (
            payment_id, merchant_id, processor_merchant_id, organization_id, profile_id, status, amount, currency,
            description, return_url, metadata, client_secret, active_attempt_id, attempt_count, session_expiry,
            is_payment_id_from_merchant, request_incremental_authorization, force_3ds_challenge, force_3ds_challenge_trigger,
            settlement_conclusion_applied, created_by, updated_by, created_at, modified_at, last_synced)
        values ($1, $2, $2, $3, $4, $5::"IntentStatus", $6, $7::"Currency", $8, $9, $10, $11, $12, 1, $13,
            $14, 'false', false, false, false, $15, $16, $17, $17, $17)
        """;

    private const string InsertAttempt = """
        insert into payment_attempt (
            attempt_id, payment_id, merchant_id, processor_merchant_id, organization_id, profile_id, status, amount, net_amount, currency,
            capture_method, authentication_type, amount_capturable, confirm, routing_approach, external_three_ds_authentication_attempted,
            created_by, updated_by, created_at, modified_at, last_synced)
        values ($1, $2, $3, $3, $4, $5, $6::"AttemptStatus", $7, $7, $8::"Currency",
            $9::"CaptureMethod", 'no_three_ds', 0, $10, 'default_fallback', false, $11, $12, $13, $13, $13)
        """;

    private const string SelectPayment = """
        select i.payment_id, i.merchant_id, i.organization_id, i.profile_id, a.attempt_id, i.status::text, a.status::text,
            i.amount, i.currency::text, a.capture_method::text, i.client_secret, i.created_at, i.modified_at, i.session_expiry,
            i.description, i.return_url, i.metadata::text, a.payment_method_type, a.payment_method_data::text,
            a.connector, a.merchant_connector_id, a.connector_transaction_id, a.amount_to_capture, i.amount_captured, a.amount_capturable,
            a.cancellation_reason, a.error_code, a.error_message, a.error_reason, a.issuer_error_code, a.issuer_error_message,
            a.network_details ->> 'network_advice_code', i.is_payment_id_from_merchant, o.payment_id is not null,
            a.network_transaction_id, a.extended_authorization_applied, a.is_overcapture_enabled
        from payment_intent i
        join payment_attempt a on a.attempt_id = i.active_attempt_id and a.merchant_id = i.merchant_id
        left join dotnet.payment_ownership o on o.merchant_id = i.merchant_id and o.payment_id = i.payment_id
        where i.payment_id = $1 and i.merchant_id = $2
        """;

    private const string UpdateIntent = """
        update payment_intent set status = $4::"IntentStatus", amount_captured = $5, modified_at = $6, last_synced = $6,
            feature_metadata = case when $7 then '{"gateway_system":"unified_connector_service","multi_currency_processing":null}'::json else feature_metadata end,
            incremental_authorization_allowed = case when $7 then false else incremental_authorization_allowed end,
            updated_by = $8
        where payment_id = $1 and merchant_id = $2 and status = $3::"IntentStatus"
        """;

    private const string UpdateAttempt = """
        update payment_attempt set status = $4::"AttemptStatus", connector = $6, merchant_connector_id = $7,
            connector_transaction_id = $8, connector_response_reference_id = case when $9::text is null then $8 end,
            connector_request_reference_id = case when $5 then attempt_id end,
            payment_method = case when $5 then 'card' end, payment_method_type = $10, payment_method_data = $11,
            card_discovery = case when $5 then 'manual'::"CardDiscovery" end,
            applied_overrides = case when $5 then jsonb_build_object('capture_method_applied', capture_method::text) end,
            amount_to_capture = $12, amount_capturable = $13, cancellation_reason = $14,
            error_code = $9, error_message = $15, error_reason = $16, unified_code = $17, unified_message = $18,
            issuer_error_code = $19, issuer_error_message = $20, network_details = $21, error_details = $22,
            modified_at = $23, last_synced = $23, updated_by = $24,
            network_transaction_id = $25, extended_authorization_applied = $26, is_overcapture_enabled = $27
        where attempt_id = $1 and merchant_id = $2 and status = $3::"AttemptStatus"
        """;

    private const string SelectRefund = """
        select refund_id, internal_reference_id, payment_id, merchant_id, organization_id, profile_id, attempt_id, connector, merchant_connector_id,
            connector_transaction_id, total_amount, refund_amount, currency::text, refund_status::text, created_at, modified_at,
            refund_reason, metadata::text, connector_refund_id, sent_to_gateway, refund_error_code, refund_error_message,
            issuer_error_code, issuer_error_message
        from refund
        """;

    /// <summary>Serialises refunds of one payment: the second waits here until the first has committed its row.</summary>
    private const string LockCaptured = "select coalesce(amount_captured, 0) from payment_intent where payment_id = $1 and merchant_id = $2 for update";

    private const string SelectRefundAmounts = "select refund_amount, refund_status::text from refund where payment_id = $1 and merchant_id = $2";

    private const string InsertRefund = """
        insert into refund (
            refund_id, external_reference_id, internal_reference_id, payment_id, merchant_id, processor_merchant_id, organization_id, profile_id, attempt_id,
            connector, merchant_connector_id, connector_transaction_id, refund_type, total_amount, refund_amount, currency, refund_status,
            sent_to_gateway, refund_reason, description, metadata, refund_arn, created_by, updated_by, created_at, modified_at)
        values ($1, $1, $2, $3, $4, $4, $5, $6, $7, $8, $9, $10, 'instant_refund', $11, $12, $13::"Currency", 'pending',
            false, $14, $14, $15, '', $16, $17, $18, $18)
        """;

    private const string UpdateRefund = """
        update refund set refund_status = $4::"RefundStatus", connector_refund_id = $5, sent_to_gateway = $6, refund_error_code = $7,
            refund_error_message = $8, unified_code = $9, unified_message = $10, issuer_error_code = $11, issuer_error_message = $12,
            modified_at = $13, updated_by = $14
        where refund_id = $1 and merchant_id = $2 and refund_status = $3::"RefundStatus"
        """;

    private const string UpdateRefundedTotal = """
        update payment_intent set state_metadata = '{"post_capture_void":null,"total_disputed_amount":null}'::jsonb || coalesce(state_metadata, '{}')
            || jsonb_build_object('total_refunded_amount', (
                select coalesce(sum(refund_amount), 0) from refund where payment_id = $1 and merchant_id = $2 and refund_status = 'success'))
        where payment_id = $1 and merchant_id = $2
        """;

    /// <summary>The first check comes well after any request still in progress has given up.</summary>
    private const string FirstCheck = "interval '5 minutes'";

    private const string ScheduleCheck = $"""
        update dotnet.payment_ownership set next_check_at = case when $3 then coalesce(next_check_at, $4 + {FirstCheck}) end
        where payment_id = $1 and merchant_id = $2
        """;

    private const string ClaimDueChecks = $"""
        update dotnet.payment_ownership o
        set next_check_at = now() at time zone 'utc' + greatest({FirstCheck}, (now() at time zone 'utc' - o.created_at) / 4)
        from (
            select merchant_id, payment_id from dotnet.payment_ownership
            where next_check_at <= now() at time zone 'utc' order by next_check_at limit $1 for update skip locked) due
        where o.merchant_id = due.merchant_id and o.payment_id = due.payment_id
        returning o.merchant_id, o.payment_id
        """;

    private const string LockOwnership = "select 1 from dotnet.payment_ownership where payment_id = $1 and merchant_id = $2 for update";

    private const string StopCheckingIfSettled = """
        update dotnet.payment_ownership set next_check_at = null
        where payment_id = $1 and merchant_id = $2
        and not exists (select 1 from payment_intent where payment_id = $1 and merchant_id = $2 and status = 'processing')
        and not exists (select 1 from refund where payment_id = $1 and merchant_id = $2 and refund_status = 'pending')
        """;

    private const string SelectPaymentId = """
        select payment_id from payment_attempt
        where merchant_id = $1 and merchant_connector_id = $2 and (attempt_id = $3 or connector_transaction_id = $4)
        order by attempt_id is not distinct from $3 desc limit 1
        """;

    private const string SelectRefundId = """
        select refund_id from refund
        where merchant_id = $1 and merchant_connector_id = $2 and (refund_id = $3 or connector_refund_id = $4)
        order by refund_id is not distinct from $3 desc limit 1
        """;

    public async Task CreateAsync(Payment payment, CancellationToken cancellation)
    {
        await using var connection = await database.OpenConnectionAsync(cancellation);
        await using var transaction = await connection.BeginTransactionAsync(cancellation);
        await using var batch = new NpgsqlBatch(connection, transaction)
        {
            BatchCommands =
            {
                Command(InsertIntent, payment.PaymentId, payment.MerchantId, payment.OrganizationId, payment.ProfileId, payment.Status.ToSnakeCase(),
                    payment.Amount, payment.Currency, payment.Description, payment.ReturnUrl, Json(payment.Metadata), payment.ClientSecret,
                    payment.AttemptId, payment.ExpiresAt, payment.MerchantChoseId, CreatedBy(payment.MerchantId), StorageScheme, payment.CreatedAt),
                Command(InsertAttempt, payment.AttemptId, payment.PaymentId, payment.MerchantId, payment.OrganizationId, payment.ProfileId,
                    payment.AttemptStatus.ToSnakeCase(), payment.Amount, payment.Currency, payment.CaptureMethod.ToSnakeCase(), payment.ConfirmedOnCreate,
                    CreatedBy(payment.MerchantId), StorageScheme, payment.CreatedAt),
                Command(InsertOwnership, payment.MerchantId, payment.PaymentId),
            },
        };
        try
        {
            await batch.ExecuteNonQueryAsync(cancellation);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw ApiException.DuplicatePayment();
        }
        await transaction.CommitAsync(cancellation);
    }

    public async Task<Payment?> FindAsync(string merchantId, string paymentId, CancellationToken cancellation)
    {
        await using var batch = database.CreateBatch();
        batch.BatchCommands.Add(Command(SelectPayment, paymentId, merchantId));
        batch.BatchCommands.Add(Command(SelectRefund + " where payment_id = $1 and merchant_id = $2 order by created_at", paymentId, merchantId));
        await using var reader = await batch.ExecuteReaderAsync(cancellation);

        if (!await reader.ReadAsync(cancellation)) return null;
        var payment = ReadPayment(reader);

        await reader.NextResultAsync(cancellation);
        var refunds = new List<Refund>();
        while (await reader.ReadAsync(cancellation)) refunds.Add(ReadRefund(reader));
        return payment with { Refunds = refunds };
    }

    public async Task<bool> TryUpdateAsync(Payment current, Payment next, bool announce, CancellationToken cancellation)
    {
        await using var connection = await database.OpenConnectionAsync(cancellation);
        // Read and signed before the transaction, so that no row is locked for longer.
        var told = announce ? await events.PrepareAsync(connection, next, cancellation) : null;
        await using var transaction = await connection.BeginTransactionAsync(cancellation);
        var failure = next.Failure;
        await using var batch = new NpgsqlBatch(connection, transaction)
        {
            BatchCommands =
            {
                Command(UpdateIntent, next.PaymentId, next.MerchantId, current.Status.ToSnakeCase(), next.Status.ToSnakeCase(),
                    Nullable(next.AmountCaptured), next.ModifiedAt, next.IsConfirmed, StorageScheme),
                Command(UpdateAttempt, next.AttemptId, next.MerchantId, current.AttemptStatus.ToSnakeCase(), next.AttemptStatus.ToSnakeCase(),
                    next.IsConfirmed, next.Connector, next.ConnectorAccountId, next.ConnectorTransactionId, failure?.Code,
                    next.PaymentMethodType, Json(CardJson.Write(next.Card)), Nullable(next.AmountToCapture), next.AmountCapturable, next.CancellationReason,
                    failure?.Message, failure?.Reason, failure is null ? null : ConnectorFailure.UnifiedCode, failure is null ? null : ConnectorFailure.UnifiedMessage,
                    failure?.IssuerCode, failure?.IssuerMessage, Json(FailureJson.NetworkDetails(failure)), Json(FailureJson.ErrorDetails(failure)),
                    next.ModifiedAt, StorageScheme, next.NetworkTransactionId, Nullable(next.ExtendedAuthorizationApplied), Nullable(next.OvercaptureEnabled)),
            },
        };
        if (IntentStatus.Processing == current.Status || IntentStatus.Processing == next.Status)
            batch.BatchCommands.Add(Command(ScheduleCheck, next.PaymentId, next.MerchantId, next.Status == IntentStatus.Processing, next.ModifiedAt));
        if (told is not null) batch.BatchCommands.Add(told);
        await batch.ExecuteNonQueryAsync(cancellation);

        // Both rows or neither. Disposing the transaction without a commit rolls it back.
        if (batch.BatchCommands[0].RecordsAffected != 1 || batch.BatchCommands[1].RecordsAffected != 1) return false;
        await transaction.CommitAsync(cancellation);
        return true;
    }

    public async Task CreateRefundAsync(Refund refund, CancellationToken cancellation)
    {
        await using var connection = await database.OpenConnectionAsync(cancellation);
        await using var transaction = await connection.BeginTransactionAsync(cancellation);

        long captured;
        var earlier = new List<(long Amount, RefundStatus Status)>();
        await using (var batch = new NpgsqlBatch(connection, transaction)
        {
            BatchCommands = { Command(LockCaptured, refund.PaymentId, refund.MerchantId), Command(SelectRefundAmounts, refund.PaymentId, refund.MerchantId) },
        })
        await using (var reader = await batch.ExecuteReaderAsync(cancellation))
        {
            if (!await reader.ReadAsync(cancellation)) throw ApiException.PaymentNotFound();
            captured = reader.GetInt64(0);
            await reader.NextResultAsync(cancellation);
            while (await reader.ReadAsync(cancellation)) earlier.Add((reader.GetInt64(0), SnakeCase.Parse<RefundStatus>(reader.GetString(1))));
        }

        if (refund.Amount > PaymentRules.Refundable(captured, earlier)) throw ApiException.RefundExceedsPayment();
        if (earlier.Count > PaymentRules.MaxEarlierRefunds) throw ApiException.TooManyRefunds();

        await using var insert = new NpgsqlBatch(connection, transaction)
        {
            BatchCommands =
            {
                Command(InsertRefund, refund.RefundId, refund.InternalReferenceId, refund.PaymentId, refund.MerchantId, refund.OrganizationId, refund.ProfileId,
                    refund.AttemptId, refund.Connector, refund.ConnectorAccountId, refund.ConnectorTransactionId, refund.PaymentAmount, refund.Amount,
                    refund.Currency, refund.Reason, Json(refund.Metadata), CreatedBy(refund.MerchantId), StorageScheme, refund.CreatedAt),
                Command(ScheduleCheck, refund.PaymentId, refund.MerchantId, true, refund.CreatedAt),
            },
        };
        try
        {
            await insert.ExecuteNonQueryAsync(cancellation);
        }
        catch (PostgresException exception) when (exception.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            throw ApiException.DuplicateRefund();
        }
        await transaction.CommitAsync(cancellation);
    }

    public async Task<Refund?> FindRefundAsync(string merchantId, string refundId, CancellationToken cancellation)
    {
        await using var batch = database.CreateBatch();
        batch.BatchCommands.Add(Command(SelectRefund + """
             where refund_id = $1 and merchant_id = $2
             and exists (select 1 from dotnet.payment_ownership o where o.merchant_id = refund.merchant_id and o.payment_id = refund.payment_id)
            """, refundId, merchantId));
        await using var reader = await batch.ExecuteReaderAsync(cancellation);
        return await reader.ReadAsync(cancellation) ? ReadRefund(reader) : null;
    }

    public async Task<bool> TryUpdateRefundAsync(RefundStatus expected, Refund next, CancellationToken cancellation)
    {
        await using var connection = await database.OpenConnectionAsync(cancellation);
        var told = await events.PrepareAsync(connection, next, cancellation);
        await using var transaction = await connection.BeginTransactionAsync(cancellation);
        var failure = next.Failure;
        await using var batch = new NpgsqlBatch(connection, transaction);
        batch.BatchCommands.Add(Command(UpdateRefund, next.RefundId, next.MerchantId, expected.ToSnakeCase(), next.Status.ToSnakeCase(), next.ConnectorRefundId,
            next.SentToGateway, failure?.Code, failure?.Reason ?? failure?.Message, failure is null ? null : ConnectorFailure.UnifiedCode,
            failure is null ? null : ConnectorFailure.UnifiedMessage, failure?.IssuerCode, failure?.IssuerMessage, next.ModifiedAt, StorageScheme));
        if (RefundStatus.Success == expected || RefundStatus.Success == next.Status) batch.BatchCommands.Add(Command(UpdateRefundedTotal, next.PaymentId, next.MerchantId));
        if (told is not null) batch.BatchCommands.Add(told);
        await batch.ExecuteNonQueryAsync(cancellation);

        if (batch.BatchCommands[0].RecordsAffected != 1) return false;
        await transaction.CommitAsync(cancellation);
        return true;
    }

    public Task<string?> FindPaymentIdAsync(string merchantId, string connectorAccountId, string? attemptId, string? transactionId, CancellationToken cancellation) =>
        FindIdAsync(Command(SelectPaymentId, merchantId, connectorAccountId, attemptId, transactionId), cancellation);

    public Task<string?> FindRefundIdAsync(string merchantId, string connectorAccountId, string? refundId, string? connectorRefundId, CancellationToken cancellation) =>
        FindIdAsync(Command(SelectRefundId, merchantId, connectorAccountId, refundId, connectorRefundId), cancellation);

    public async Task<IReadOnlyList<(string MerchantId, string PaymentId)>> ClaimDueChecksAsync(int limit, CancellationToken cancellation)
    {
        await using var batch = database.CreateBatch();
        batch.BatchCommands.Add(Command(ClaimDueChecks, limit));
        await using var reader = await batch.ExecuteReaderAsync(cancellation);
        var due = new List<(string, string)>();
        while (await reader.ReadAsync(cancellation)) due.Add((reader.GetString(0), reader.GetString(1)));
        return due;
    }

    public async Task StopCheckingIfSettledAsync(string merchantId, string paymentId, CancellationToken cancellation)
    {
        await using var connection = await database.OpenConnectionAsync(cancellation);
        await using var transaction = await connection.BeginTransactionAsync(cancellation);
        // Creating a refund updates the same row, so the second statement sees every refund that was created before it.
        foreach (var sql in new[] { LockOwnership, StopCheckingIfSettled })
        {
            await using var batch = new NpgsqlBatch(connection, transaction) { BatchCommands = { Command(sql, paymentId, merchantId) } };
            await batch.ExecuteNonQueryAsync(cancellation);
        }
        await transaction.CommitAsync(cancellation);
    }

    private async Task<string?> FindIdAsync(NpgsqlBatchCommand command, CancellationToken cancellation)
    {
        await using var batch = database.CreateBatch();
        batch.BatchCommands.Add(command);
        return (string?)await batch.ExecuteScalarAsync(cancellation);
    }

    private static Payment ReadPayment(DbDataReader row)
    {
        var column = 0;
        var payment = new Payment
        {
            PaymentId = row.GetString(column++),
            MerchantId = row.GetString(column++),
            OrganizationId = row.GetString(column++),
            ProfileId = Text(row, column++)!,
            AttemptId = row.GetString(column++),
            Status = SnakeCase.Parse<IntentStatus>(row.GetString(column++)),
            AttemptStatus = SnakeCase.Parse<AttemptStatus>(row.GetString(column++)),
            Amount = row.GetInt64(column++),
            Currency = Text(row, column++)!,
            CaptureMethod = OwnedCaptureMethod(row, column++),
            ClientSecret = Text(row, column++)!,
            CreatedAt = row.GetDateTime(column++),
            ModifiedAt = row.GetDateTime(column++),
            ExpiresAt = row.GetDateTime(column++),
            Description = Text(row, column++),
            ReturnUrl = Text(row, column++),
            Metadata = Text(row, column++),
            PaymentMethodType = Text(row, column++),
            Card = CardJson.Read(Text(row, column++)),
            Connector = Text(row, column++),
            ConnectorAccountId = Text(row, column++),
            ConnectorTransactionId = Text(row, column++),
            AmountToCapture = Number(row, column++),
            AmountCaptured = Number(row, column++),
            AmountCapturable = row.GetInt64(column++),
            CancellationReason = Text(row, column++),
            Failure = Text(row, column++) is { } code
                ? new ConnectorFailure(code, Text(row, column++) ?? "", Text(row, column++), Text(row, column++), Text(row, column++), Text(row, column))
                : null,
            MerchantChoseId = !row.IsDBNull(MerchantChoseIdColumn) && row.GetBoolean(MerchantChoseIdColumn),
            NetworkTransactionId = Text(row, NetworkTransactionIdColumn),
            ExtendedAuthorizationApplied = Flag(row, ExtendedAuthorizationColumn),
            OvercaptureEnabled = Flag(row, OvercaptureColumn),
        };
        return payment;
    }

    private const int MerchantChoseIdColumn = 32;
    private const int OwnedColumn = 33;
    private const int NetworkTransactionIdColumn = 34;
    private const int ExtendedAuthorizationColumn = 35;
    private const int OvercaptureColumn = 36;

    /// <summary>
    /// Checked before the rest of the row is read, because a payment that Rust owns can hold values this router does not know.
    /// </summary>
    private static CaptureMethod OwnedCaptureMethod(DbDataReader row, int column) =>
        row.GetBoolean(OwnedColumn)
            ? SnakeCase.Parse<CaptureMethod>(row.GetString(column))
            : throw ApiException.NotSupported("A payment created by the Rust router");

    private static Refund ReadRefund(DbDataReader row) => new()
    {
        RefundId = row.GetString(0),
        InternalReferenceId = row.GetString(1),
        PaymentId = row.GetString(2),
        MerchantId = row.GetString(3),
        OrganizationId = row.GetString(4),
        ProfileId = Text(row, 5)!,
        AttemptId = row.GetString(6),
        Connector = row.GetString(7),
        ConnectorAccountId = Text(row, 8)!,
        ConnectorTransactionId = row.GetString(9),
        PaymentAmount = row.GetInt64(10),
        Amount = row.GetInt64(11),
        Currency = row.GetString(12),
        Status = SnakeCase.Parse<RefundStatus>(row.GetString(13)),
        CreatedAt = row.GetDateTime(14),
        ModifiedAt = row.GetDateTime(15),
        Reason = Text(row, 16),
        Metadata = Text(row, 17),
        ConnectorRefundId = Text(row, 18),
        SentToGateway = row.GetBoolean(19),
        Failure = Text(row, 20) is { } code ? new ConnectorFailure(code, Text(row, 21) ?? "", null, Text(row, 22), Text(row, 23), null) : null,
    };

    private static string? Text(DbDataReader row, int column) => row.IsDBNull(column) ? null : row.GetString(column);
    private static long? Number(DbDataReader row, int column) => row.IsDBNull(column) ? null : row.GetInt64(column);

    private static bool? Flag(DbDataReader row, int column) => row.IsDBNull(column) ? null : row.GetBoolean(column);

    private static string CreatedBy(string merchantId) => $"Api:{merchantId}";

    internal static NpgsqlParameter Json(string? json) => new() { Value = (object?)json ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Jsonb };
    private static NpgsqlParameter Nullable(long? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Bigint };
    private static NpgsqlParameter Nullable(bool? value) => new() { Value = (object?)value ?? DBNull.Value, NpgsqlDbType = NpgsqlDbType.Boolean };

    internal static NpgsqlBatchCommand Command(string sql, params ReadOnlySpan<object?> values)
    {
        var command = new NpgsqlBatchCommand(sql);
        foreach (var value in values)
        {
            command.Parameters.Add(value switch
            {
                NpgsqlParameter parameter => parameter,
                null => new NpgsqlParameter { Value = DBNull.Value, NpgsqlDbType = NpgsqlDbType.Text },
                _ => new NpgsqlParameter { Value = value },
            });
        }
        return command;
    }
}

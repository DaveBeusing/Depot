// Copyright (c) 2026 David Beusing
// Licensed under the MIT License.

using Depot.Data;
using Depot.Models;
using Depot.Repositories;
using Depot.Services;

using Xunit;

namespace Depot.Tests;

public sealed class ProcurementSourcingTests
{
	[Fact]
	public async Task RequisitionToPurchaseOrderRequiresExplicitAwardAndPreservesEvidence()
	{
		await using var context = await ProcurementTestContext.CreateSqliteAsync();
		var draft = await context.Sourcing.SaveRequisitionAsync(new PurchaseRequisition
		{
			RequiredByDate = DateTime.Today.AddDays(10),
			BusinessJustification = "Production material demand",
			Lines = [new PurchaseRequisitionLine { ItemId = context.ItemId, Quantity = 5, Notes = "Required for build" }]
		});
		Assert.Equal(PurchaseRequisitionStatus.Draft, draft.Status);

		var submitted = await context.Sourcing.SubmitAsync(draft.Id, draft.Version);
		await Assert.ThrowsAsync<InvalidOperationException>(() => context.Sourcing.ApproveAsync(submitted.Id, submitted.Version, "Self approval must fail"));

		context.SignInApprover();
		var approved = await context.Sourcing.ApproveAsync(submitted.Id, submitted.Version, "Approved");
		Assert.Equal(PurchaseRequisitionStatus.Approved, approved.Status);

		context.SignInAdministrator();
		var rfq = await context.Sourcing.CreateRfqAsync(approved.Id, [context.SupplierId], DateTime.Today.AddDays(3));
		Assert.Equal(RequestForQuotationStatus.Open, rfq.Status);
		var rfqDetails = await context.Sourcing.GetRfqAsync(rfq.Id) ?? throw new InvalidOperationException();
		var requestedLine = Assert.Single(rfqDetails.Lines);

		await Assert.ThrowsAsync<InvalidOperationException>(() => context.Sourcing.CaptureQuoteResponseAsync(new SupplierQuoteResponse
		{
			RequestForQuotationId = rfq.Id,
			SupplierId = context.SupplierId,
			Currency = "EUR",
			Lines = [new SupplierQuoteResponseLine { RequestForQuotationLineId = requestedLine.Id, ItemId = requestedLine.ItemId, Quantity = 6, UnitPrice = 12.5m }]
		}));

		var expensive = await context.Sourcing.CaptureQuoteResponseAsync(Quote(rfq.Id, requestedLine, context.SupplierId, 14m, "Q-HIGH"));
		var preferred = await context.Sourcing.CaptureQuoteResponseAsync(Quote(rfq.Id, requestedLine, context.SupplierId, 11m, "Q-LOW"));
		var comparison = await context.Sourcing.CompareAsync(rfq.Id);
		Assert.Equal([preferred.Id, expensive.Id], comparison.Select(row => row.SupplierQuoteResponseId).ToArray());
		Assert.All(comparison, row => Assert.False(row.IsSelected));

		await Assert.ThrowsAsync<InvalidOperationException>(() => context.Sourcing.ConvertSelectedQuoteToPurchaseOrderAsync(rfq.Id));
		var awarded = await context.Sourcing.SelectQuoteAsync(rfq.Id, rfqDetails.Version, preferred.Id);
		Assert.Equal(RequestForQuotationStatus.Awarded, awarded.Status);

		var purchaseOrderId = await context.Sourcing.ConvertSelectedQuoteToPurchaseOrderAsync(rfq.Id);
		Assert.Equal(purchaseOrderId, await context.Sourcing.ConvertSelectedQuoteToPurchaseOrderAsync(rfq.Id));
		var evidence = await context.Sourcing.GetEvidenceByPurchaseOrderAsync(purchaseOrderId);
		Assert.NotNull(evidence);
		Assert.Equal(draft.Id, evidence!.PurchaseRequisitionId);
		Assert.Equal(rfq.Id, evidence.RequestForQuotationId);
		Assert.Equal(preferred.Id, evidence.SupplierQuoteResponseId);
		var purchaseOrder = await context.Orders.GetByIdAsync(purchaseOrderId) ?? throw new InvalidOperationException();
		Assert.Equal(PurchaseOrderStatus.Draft, purchaseOrder.Status);
		Assert.Equal(context.SupplierId, purchaseOrder.SupplierId);
		Assert.Equal(5, Assert.Single(purchaseOrder.Lines).Quantity);
		Assert.Equal(11m, purchaseOrder.Lines[0].UnitPrice);
	}

	[Fact]
	public async Task AwardedQuoteMustMatchActivePurchaseOrderPriceCurrency()
	{
		await using var context = await ProcurementTestContext.CreateSqliteAsync();
		await ConfigureInventoryAccountingAsync(context, isActive: true);

		var (foreignRfq, foreignQuote) = await AwardQuoteAsync(context, "USD");
		var stockLocations = await context.ScalarAsync(
			"SELECT COUNT(*) FROM Inventories WHERE ItemId=$ItemId;",
			new DatabaseParameter("$ItemId", context.ItemId));

		var error = await Assert.ThrowsAsync<InvalidOperationException>(
			() => context.Sourcing.ConvertSelectedQuoteToPurchaseOrderAsync(foreignRfq.Id));

		Assert.Contains("USD", error.Message);
		Assert.Contains("EUR", error.Message);
		Assert.Equal(0, await context.ScalarAsync("SELECT COUNT(*) FROM PurchaseOrders WHERE SupplierId=$SupplierId;",
			new DatabaseParameter("$SupplierId", context.SupplierId)));
		Assert.Equal(0, await context.ScalarAsync("SELECT COUNT(*) FROM PurchaseOrderLines WHERE ItemId=$ItemId;",
			new DatabaseParameter("$ItemId", context.ItemId)));
		Assert.Equal(0, await context.ScalarAsync("SELECT COUNT(*) FROM ProcurementSourcingEvidence WHERE RequestForQuotationId=$RfqId;",
			new DatabaseParameter("$RfqId", foreignRfq.Id)));
		Assert.Equal(stockLocations, await context.ScalarAsync("SELECT COUNT(*) FROM Inventories WHERE ItemId=$ItemId;",
			new DatabaseParameter("$ItemId", context.ItemId)));
		Assert.Equal(0, await context.ScalarAsync("SELECT COUNT(*) FROM StockMovements WHERE InventoryId=$InventoryId;",
			new DatabaseParameter("$InventoryId", context.InventoryId)));
		Assert.Equal(0, await context.ScalarAsync("SELECT COALESCE(SUM(Quantity), 0) FROM StockMovements WHERE InventoryId=$InventoryId;",
			new DatabaseParameter("$InventoryId", context.InventoryId)));

		var stillAwarded = Assert.IsType<RequestForQuotation>(await context.Sourcing.GetRfqAsync(foreignRfq.Id));
		Assert.Equal(RequestForQuotationStatus.Awarded, stillAwarded.Status);
		Assert.Equal(foreignQuote.Id, stillAwarded.SelectedQuoteResponseId);
		Assert.Equal(foreignRfq.Version, stillAwarded.Version);
		Assert.Null(stillAwarded.ConvertedPurchaseOrderId);
		var requisition = Assert.IsType<PurchaseRequisition>(
			await context.Sourcing.GetRequisitionAsync(foreignRfq.PurchaseRequisitionId));
		Assert.Equal(PurchaseRequisitionStatus.Approved, requisition.Status);

		var (matchingRfq, matchingQuote) = await AwardQuoteAsync(context, "EUR");
		var orderId = await context.Sourcing.ConvertSelectedQuoteToPurchaseOrderAsync(matchingRfq.Id);
		Assert.Equal(orderId, await context.Sourcing.ConvertSelectedQuoteToPurchaseOrderAsync(matchingRfq.Id));
		Assert.Equal(1, await context.ScalarAsync("SELECT COUNT(*) FROM PurchaseOrders WHERE SupplierId=$SupplierId;",
			new DatabaseParameter("$SupplierId", context.SupplierId)));
		var order = Assert.IsType<PurchaseOrder>(await context.Orders.GetByIdAsync(orderId));
		Assert.Equal(PurchaseOrderStatus.Draft, order.Status);
		var orderLine = Assert.Single(order.Lines);
		Assert.Equal(100m, orderLine.UnitPrice);
		Assert.Equal(Assert.Single(matchingQuote.Lines).Quantity, orderLine.Quantity);
		var evidence = Assert.IsType<ProcurementSourcingEvidence>(await context.Sourcing.GetEvidenceByPurchaseOrderAsync(orderId));
		Assert.Equal(matchingRfq.PurchaseRequisitionId, evidence.PurchaseRequisitionId);
		Assert.Equal(matchingRfq.Id, evidence.RequestForQuotationId);
		Assert.Equal(matchingQuote.Id, evidence.SupplierQuoteResponseId);
		var source = Assert.Single(await context.Sourcing.CompareAsync(matchingRfq.Id));
		Assert.Equal("EUR", source.Currency);
		Assert.Equal(100m, source.UnitPrice);
	}

	[Theory]
	[InlineData(false)]
	[InlineData(true)]
	public async Task QuoteConversionWithoutActiveInventoryAccountingDoesNotAssumeCurrency(bool configureInactive)
	{
		await using var context = await ProcurementTestContext.CreateSqliteAsync();
		Assert.Null(await new FinanceInventoryAccountingRepository(context.Data).GetConfigurationAsync());
		if (configureInactive) await ConfigureInventoryAccountingAsync(context, isActive: false);
		var (rfq, quote) = await AwardQuoteAsync(context, "USD");

		var orderId = await context.Sourcing.ConvertSelectedQuoteToPurchaseOrderAsync(rfq.Id);

		var order = Assert.IsType<PurchaseOrder>(await context.Orders.GetByIdAsync(orderId));
		Assert.Equal(100m, Assert.Single(order.Lines).UnitPrice);
		var evidence = Assert.IsType<ProcurementSourcingEvidence>(await context.Sourcing.GetEvidenceByPurchaseOrderAsync(orderId));
		Assert.Equal(quote.Id, evidence.SupplierQuoteResponseId);
	}

	[Fact]
	public async Task ExpiredQuoteCannotBeAwardedAndQuoteEvidenceLocksAfterAward()
	{
		await using var context = await ProcurementTestContext.CreateSqliteAsync();
		var rfq = await CreateApprovedRfqAsync(context);
		var details = await context.Sourcing.GetRfqAsync(rfq.Id) ?? throw new InvalidOperationException();
		var line = Assert.Single(details.Lines);

		var expired = Quote(rfq.Id, line, context.SupplierId, 10m, "Q-EXPIRED");
		expired.ValidUntil = DateTime.Today.AddDays(-1);
		expired = await context.Sourcing.CaptureQuoteResponseAsync(expired);
		Assert.Equal(SupplierQuoteResponseStatus.Expired, expired.Status);
		await Assert.ThrowsAsync<InvalidOperationException>(() => context.Sourcing.SelectQuoteAsync(rfq.Id, details.Version, expired.Id));

		var active = await context.Sourcing.CaptureQuoteResponseAsync(Quote(rfq.Id, line, context.SupplierId, 10.5m, "Q-ACTIVE"));
		var attachment = await context.BusinessAttachments.AddAsync(
			BusinessAttachmentEntityKind.SupplierQuoteResponse,
			active.Id,
			"quote.pdf",
			"application/pdf",
			new MemoryStream([1, 2, 3]),
			"Supplier quotation",
			"Quote");
		await context.Sourcing.SelectQuoteAsync(rfq.Id, details.Version, active.Id);
		await Assert.ThrowsAsync<InvalidOperationException>(() => context.BusinessAttachments.ReplaceAsync(
			attachment.Id,
			attachment.Version,
			"quote-revised.pdf",
			"application/pdf",
			new MemoryStream([4, 5, 6])));
	}


	[Fact]
	public async Task ReturnedRequisitionClosesApprovalSnapshotAndResubmitCreatesFreshInstance()
	{
		await using var context = await ProcurementTestContext.CreateSqliteAsync();
		var policy = await context.ApprovalPolicies.CreateAsync(new ApprovalPolicy
		{
			Name = "Purchase requisition approval",
			SubjectKind = ApprovalSubjectKind.PurchaseRequisition,
			Priority = 100,
			Stages =
			[
				new ApprovalPolicyStage
				{
					Order = 1,
					Name = "Buyer approval",
					Approvers = [new ApprovalApproverTarget { Kind = ApprovalApproverKind.Role, RoleCode = SystemRoleCatalog.ApproverCode }]
				}
			]
		});
		policy = await context.ApprovalPolicies.ActivateAsync(policy.Id, policy.Version);

		var draft = await context.Sourcing.SaveRequisitionAsync(new PurchaseRequisition
		{
			BusinessJustification = "Demand requiring revision",
			Lines = [new PurchaseRequisitionLine { ItemId = context.ItemId, Quantity = 2 }]
		});
		var submitted = await context.Sourcing.SubmitAsync(draft.Id, draft.Version);
		var firstInstance = await context.ApprovalPolicies.GetPendingInstanceAsync(
			ApprovalSubjectKind.PurchaseRequisition,
			submitted.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
		Assert.NotNull(firstInstance);

		context.SignInApprover();
		var returned = await context.Sourcing.ReturnAsync(submitted.Id, submitted.Version, "Please revise");
		Assert.Equal(PurchaseRequisitionStatus.Returned, returned.Status);
		Assert.Null(await context.ApprovalPolicies.GetPendingInstanceAsync(
			ApprovalSubjectKind.PurchaseRequisition,
			returned.Id.ToString(System.Globalization.CultureInfo.InvariantCulture)));

		context.SignInAdministrator();
		var resubmitted = await context.Sourcing.SubmitAsync(returned.Id, returned.Version);
		var secondInstance = await context.ApprovalPolicies.GetPendingInstanceAsync(
			ApprovalSubjectKind.PurchaseRequisition,
			resubmitted.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
		Assert.NotNull(secondInstance);
		Assert.NotEqual(firstInstance!.Id, secondInstance!.Id);
	}


	[Fact]
	public async Task SeparateRfqsForSameRequisitionCannotCreateDuplicatePurchaseOrders()
	{
		await using var context = await ProcurementTestContext.CreateSqliteAsync();
		var draft = await context.Sourcing.SaveRequisitionAsync(new PurchaseRequisition
		{
			BusinessJustification = "Single demand with parallel sourcing rounds",
			Lines = [new PurchaseRequisitionLine { ItemId = context.ItemId, Quantity = 4 }]
		});
		var submitted = await context.Sourcing.SubmitAsync(draft.Id, draft.Version);
		context.SignInApprover();
		var approved = await context.Sourcing.ApproveAsync(submitted.Id, submitted.Version, "Approved");
		context.SignInAdministrator();

		var firstRfq = await context.Sourcing.CreateRfqAsync(approved.Id, [context.SupplierId], DateTime.Today.AddDays(3));
		var secondRfq = await context.Sourcing.CreateRfqAsync(approved.Id, [context.SupplierId], DateTime.Today.AddDays(4));
		var firstDetails = await context.Sourcing.GetRfqAsync(firstRfq.Id) ?? throw new InvalidOperationException();
		var secondDetails = await context.Sourcing.GetRfqAsync(secondRfq.Id) ?? throw new InvalidOperationException();
		var firstQuote = await context.Sourcing.CaptureQuoteResponseAsync(Quote(firstRfq.Id, Assert.Single(firstDetails.Lines), context.SupplierId, 9.5m, "FIRST"));
		var secondQuote = await context.Sourcing.CaptureQuoteResponseAsync(Quote(secondRfq.Id, Assert.Single(secondDetails.Lines), context.SupplierId, 9.0m, "SECOND"));
		await context.Sourcing.SelectQuoteAsync(firstRfq.Id, firstDetails.Version, firstQuote.Id);
		await context.Sourcing.SelectQuoteAsync(secondRfq.Id, secondDetails.Version, secondQuote.Id);

		await context.Sourcing.ConvertSelectedQuoteToPurchaseOrderAsync(firstRfq.Id);
		var orderCount = await context.ScalarAsync(
			"SELECT COUNT(*) FROM PurchaseOrders WHERE SupplierId=$SupplierId;",
			new DatabaseParameter("$SupplierId", context.SupplierId));

		await Assert.ThrowsAsync<ConcurrencyConflictException>(() => context.Sourcing.ConvertSelectedQuoteToPurchaseOrderAsync(secondRfq.Id));
		Assert.Equal(orderCount, await context.ScalarAsync(
			"SELECT COUNT(*) FROM PurchaseOrders WHERE SupplierId=$SupplierId;",
			new DatabaseParameter("$SupplierId", context.SupplierId)));
	}

	private static SupplierQuoteResponse Quote(long rfqId, RequestForQuotationLine line, long supplierId, decimal unitPrice, string reference) => new()
	{
		RequestForQuotationId = rfqId,
		SupplierId = supplierId,
		SupplierReference = reference,
		Currency = "EUR",
		ValidUntil = DateTime.Today.AddDays(14),
		Lines =
		[
			new SupplierQuoteResponseLine
			{
				RequestForQuotationLineId = line.Id,
				ItemId = line.ItemId,
				Quantity = line.Quantity,
				UnitPrice = unitPrice,
				MinimumOrderQuantity = line.Quantity,
				LeadTimeDays = 5
			}
		]
	};

	private static Task<long> ConfigureInventoryAccountingAsync(ProcurementTestContext context, bool isActive)
	{
		var accounting = new FinanceInventoryAccountingRepository(context.Data);
		return new DatabaseTransactionRunner(context.Data).ExecuteAsync(
			(transaction, token) => accounting.CreateConfigurationAsync(transaction, new FinanceInventoryAccountingConfiguration
			{
				LegalEntityId = Guid.NewGuid(),
				FiscalCalendarId = Guid.NewGuid(),
				PurchaseOrderPriceCurrency = new CurrencyCode("EUR"),
				GoodsReceiptPostingProfileId = 1,
				SalesIssuePostingProfileId = 2,
				IsActive = isActive
			}, token));
	}

	private static async Task<(RequestForQuotation Rfq, SupplierQuoteResponse Quote)> AwardQuoteAsync(
		ProcurementTestContext context, string currency)
	{
		var rfq = await CreateApprovedRfqAsync(context);
		var details = Assert.IsType<RequestForQuotation>(await context.Sourcing.GetRfqAsync(rfq.Id));
		var quote = Quote(rfq.Id, Assert.Single(details.Lines), context.SupplierId, 100m, $"TEST-{currency}");
		quote.Currency = currency;
		quote = await context.Sourcing.CaptureQuoteResponseAsync(quote);
		var awarded = await context.Sourcing.SelectQuoteAsync(rfq.Id, details.Version, quote.Id);
		return (awarded, quote);
	}

	private static async Task<RequestForQuotation> CreateApprovedRfqAsync(ProcurementTestContext context)
	{
		var draft = await context.Sourcing.SaveRequisitionAsync(new PurchaseRequisition
		{
			BusinessJustification = "Controlled sourcing test",
			Lines = [new PurchaseRequisitionLine { ItemId = context.ItemId, Quantity = 3 }]
		});
		var submitted = await context.Sourcing.SubmitAsync(draft.Id, draft.Version);
		context.SignInApprover();
		var approved = await context.Sourcing.ApproveAsync(submitted.Id, submitted.Version, "Approved");
		context.SignInAdministrator();
		return await context.Sourcing.CreateRfqAsync(approved.Id, [context.SupplierId], DateTime.Today.AddDays(5));
	}
}

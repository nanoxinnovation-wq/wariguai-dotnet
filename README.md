# Wariguai (.NET / C#)

Bibliothèque officielle **Wariguai** pour **C# / .NET 8+** (ASP.NET Core, Worker…), **zéro dépendance externe**.  
API officielle : `https://api.wariguai.com/api/v1` · Documentation : https://developpeur.wariguai.com/docs#sdk

## Installation

```bash
dotnet add package Wariguai
```

## Exemple rapide (Payin, Payout, SMS & Webhook)

```csharp
using Wariguai;

using var client = new WariguaiClient(Environment.GetEnvironmentVariable("WARIGUAI_SECRET_KEY")!);

// Payin (encaissement)
var paiement = await client.CreatePaymentAsync(new {
    amount = 5000, reference = "CMD-1001", return_url = "https://maboutique.bf/merci"
});

// Payout (retrait / versement sortant)
var retrait = await client.CreatePayoutAsync(new {
    channel = "ORANGE_MONEY", number = "76123456", amount = 25000, reference = "VERSEMENT-01"
}, idempotencyKey: "vers-01");

// API SMS (+indicatif obligatoire)
await client.SendSmsAsync(new { to = "+22670123456", message = "Commande confirmee." });

// Vérifier un webhook signé
var evt = WariguaiWebhook.Verify(rawBody, Request.Headers["Wariguai-Signature"]!, webhookSecret);
```

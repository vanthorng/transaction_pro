# Intuit-only cutover

Sign in with Intuit creates or resolves a user by the Intuit subject. The API issues and refreshes its own bearer session after sign-in. Password registration, login, recovery, identity linking, and the development operator key were retired. Existing migrations remain so the API can build the database from scratch.

Owners and admins can invite people to an existing subscription by their Intuit email. The API returns a shareable client link when the subscription URL is configured and a one-time code for use in Scalar or a client. The recipient signs in to Intuit and accepts with the same verified email. An ordinary member needs a company grant before accessing QBO data.

The local Docker cutover recreates only the TransactionPro PostgreSQL volume from migrations. Intuit application credentials and the QBO encryption key are read from the existing local environment configuration. The subscription and trial rules remain organization scoped.

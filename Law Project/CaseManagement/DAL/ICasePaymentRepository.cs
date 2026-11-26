using MVCCaseManagement.Models;
using System.Collections.Generic;

namespace MVCCaseManagement.DAL
{
    public interface ICasePaymentRepository
    {
        /// <summary>
        /// Gets all payment records for a specific case
        /// </summary>
        List<CasePaymentViewModel> GetPaymentsByCaseId(int caseId);
        
        /// <summary>
        /// Adds a new payment record and returns the PaymentID
        /// </summary>
        int AddPayment(CasePaymentViewModel payment);
        
        /// <summary>
        /// Deletes a payment record by ID
        /// </summary>
        bool DeletePayment(int paymentId);

        /// <summary>
        /// Retrieves the CaseID associated with a given PaymentID
        /// </summary>
        int GetCaseIdByPaymentId(int paymentId);
    }
}
